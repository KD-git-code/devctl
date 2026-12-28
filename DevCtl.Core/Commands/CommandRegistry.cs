using System.Text.RegularExpressions;
using DevCtl.Core.Models;

namespace DevCtl.Core.Commands;

/// <summary>
/// Central Universal Command Registry powering Command Palette (Ctrl+K),
/// UI buttons, keyboard shortcuts, and CLI command dispatch with
/// context-aware ranking, trailing-token parameter extraction, and MRU scoring.
/// </summary>
public sealed class CommandRegistry : ICommandRegistry
{
    private readonly Dictionary<string, DevCommandDescriptor> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public void Register(DevCommandDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Id))
            throw new ArgumentException("Command Id cannot be empty.", nameof(descriptor));

        lock (_lock)
        {
            _commands[descriptor.Id] = descriptor;
        }
    }

    public DevCommandDescriptor? Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_lock)
        {
            return _commands.TryGetValue(id.Trim(), out var cmd) ? cmd : null;
        }
    }

    public IReadOnlyList<DevCommandDescriptor> GetAll()
    {
        lock (_lock)
        {
            return _commands.Values.ToList();
        }
    }

    public IReadOnlyList<CommandSearchMatch> Search(
        string query,
        ProjectInfo? activeProject,
        string activeRoute,
        IReadOnlyDictionary<string, CommandUsageStat>? usageStats = null,
        int maxResults = 30)
    {
        var q = (query ?? "").Trim();
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var all = GetAll();
        var results = new List<CommandSearchMatch>();

        foreach (var cmd in all)
        {
            // Hide project-scoped commands when no active project is selected unless they accept a project parameter
            bool hasProjectParam = cmd.Parameters.Any(p => p.Name.Equals("project", StringComparison.OrdinalIgnoreCase));
            if (cmd.RequiresProjectContext && activeProject is null && !hasProjectParam)
                continue;

            int useCount = 0;
            int mruBoost = 0;
            if (usageStats is not null && usageStats.TryGetValue(cmd.Id, out var stat))
            {
                useCount = stat.UseCount;
                mruBoost = Math.Min(35, (int)(Math.Log2(stat.UseCount + 1) * 10));
                if ((DateTime.UtcNow - stat.LastUsedUtc).TotalHours < 24)
                    mruBoost += 12;
            }

            bool contextBoosted = (cmd.RequiresProjectContext && activeProject is not null)
                                  || cmd.Category.Equals(activeRoute, StringComparison.OrdinalIgnoreCase);
            int contextBoost = contextBoosted ? 35 : 0;

            if (string.IsNullOrEmpty(q))
            {
                results.Add(new CommandSearchMatch(cmd, 50 + contextBoost + mruBoost, null, contextBoosted, useCount));
                continue;
            }

            var (matchScore, extractedParam) = ScoreCommand(cmd, q, tokens);
            if (matchScore <= 0) continue;

            results.Add(new CommandSearchMatch(cmd, matchScore + contextBoost + mruBoost, extractedParam, contextBoosted, useCount));
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    public (bool Valid, string? Error) ValidateParameters(
        DevCommandDescriptor descriptor,
        IReadOnlyDictionary<string, string> parameters)
    {
        foreach (var spec in descriptor.Parameters)
        {
            parameters.TryGetValue(spec.Name, out var rawVal);
            var val = string.IsNullOrWhiteSpace(rawVal) ? (spec.DefaultValue ?? "") : rawVal.Trim();

            if (spec.Required && string.IsNullOrWhiteSpace(val))
                return (false, $"Missing required parameter '{spec.Label}'.");

            if (string.IsNullOrWhiteSpace(val)) continue;

            if (spec.AllowedValues is { Count: > 0 } &&
                !spec.AllowedValues.Any(a => a.Equals(val, StringComparison.OrdinalIgnoreCase)))
            {
                return (false, $"Invalid value '{val}' for '{spec.Label}'. Allowed: {string.Join(", ", spec.AllowedValues)}.");
            }

            if (!string.IsNullOrWhiteSpace(spec.ValidationPattern) &&
                !Regex.IsMatch(val, spec.ValidationPattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)))
            {
                return (false, $"Value '{val}' failed validation for '{spec.Label}'.");
            }
        }
        return (true, null);
    }

    private static (int Score, string? ExtractedParam) ScoreCommand(
        DevCommandDescriptor cmd,
        string fullQuery,
        string[] tokens)
    {
        int best = 0;
        string? extracted = null;

        // 1. Direct ID / Display / Alias / Description matching
        if (cmd.Id.Equals(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 220);
        else if (cmd.Id.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 165);
        else if (cmd.Id.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 120);

        if (cmd.DisplayName.Equals(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 210);
        else if (cmd.DisplayName.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 160);
        else if (cmd.DisplayName.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 115);

        foreach (var alias in cmd.Aliases)
        {
            if (alias.Equals(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 200);
            else if (alias.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 155);
            else if (alias.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 110);
        }

        if (cmd.Category.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 75);
        if (cmd.Description.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 65);

        // 2. Trailing-token parameter extraction (e.g., "gsw academic" or "open rsna")
        if (cmd.Parameters.Count > 0 && tokens.Length >= 2)
        {
            var searchablePrefixes = new List<string>(cmd.Aliases.Length + 2) { cmd.Id, cmd.Id.Replace('.', ' ') };
            searchablePrefixes.AddRange(cmd.Aliases);

            for (int split = tokens.Length - 1; split >= 1; split--)
            {
                var prefix = string.Join(' ', tokens.Take(split));
                var remainder = string.Join(' ', tokens.Skip(split)).Trim();
                if (string.IsNullOrWhiteSpace(remainder)) continue;

                foreach (var key in searchablePrefixes)
                {
                    if (key.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var firstParam = cmd.Parameters[0];
                        int bonus = 195;
                        if (firstParam.AllowedValues is { Count: > 0 } &&
                            firstParam.AllowedValues.Any(v => v.StartsWith(remainder, StringComparison.OrdinalIgnoreCase)))
                        {
                            bonus += 25;
                        }
                        if (bonus > best)
                        {
                            best = bonus;
                            extracted = remainder;
                        }
                    }
                }
            }
        }

        // 3. Multi-token all-words match across haystack
        if (best == 0 && tokens.Length > 1)
        {
            var haystack = $"{cmd.Id} {cmd.DisplayName} {cmd.Category} {cmd.Description} {string.Join(' ', cmd.Aliases)}";
            if (tokens.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase)))
                best = 95;
        }

        return (best, extracted);
    }
}
