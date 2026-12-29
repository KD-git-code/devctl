using Avalonia.Controls;
using Avalonia.Interactivity;
using DevCtl.Core.Models;
using DevCtl.Infrastructure;
using DevCtl.UI.Avalonia.Services;

namespace DevCtl.UI.Avalonia.Views.Shared;

public partial class ConversationsView : UserControl
{
    private sealed record ArtifactChip(string FileName, string FullPath);

    private sealed record ConvRow(
        AntigravityConversation Conversation,
        string Title,
        string WorkspaceAndTime,
        string Preview,
        IReadOnlyList<ArtifactChip> Artifacts,
        bool HasArtifacts);

    private readonly AvaloniaWorkstationHost? _host;

    public ConversationsView()
    {
        InitializeComponent();
    }

    public ConversationsView(AvaloniaWorkstationHost host) : this()
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        RefreshView();
    }

    public void RefreshView()
    {
        if (_host is null) return;
        var q = (SearchBox.Text ?? "").Trim();

        var filtered = _host.Conversations
            .Where(c => string.IsNullOrEmpty(q)
                        || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || c.NormalizedWorkspacePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || c.Preview.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.LastModifiedUtc)
            .ToList();

        var rows = filtered.Select(c =>
        {
            var artifacts = AppLauncher.ListConversationArtifacts(c.BrainDirPath)
                .Take(6)
                .Select(p => new ArtifactChip($"📄 {Path.GetFileName(p)}", p))
                .ToList();

            var ws = string.IsNullOrWhiteSpace(c.NormalizedWorkspacePath) ? "(no workspace)" : c.NormalizedWorkspacePath;
            var meta = $"{ws}  ·  {c.LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {c.StepCount} steps";

            return new ConvRow(
                Conversation: c,
                Title: string.IsNullOrWhiteSpace(c.Title) ? c.ConversationId : c.Title,
                WorkspaceAndTime: meta,
                Preview: string.IsNullOrWhiteSpace(c.Preview) ? "" : c.Preview,
                Artifacts: artifacts,
                HasArtifacts: artifacts.Count > 0);
        }).ToList();

        ConvsList.ItemsSource = rows;
        CountText.Text = $"{rows.Count} of {_host.Conversations.Count} conversation(s)";
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e) => RefreshView();

    private void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _ = _host.RefreshAllAsync(silent: true);
        RefreshView();
    }

    private void OpenConversation_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AntigravityConversation conv) return;
        var (ok, msg) = AppLauncher.OpenConversation(conv.NormalizedWorkspacePath, conv.ConversationId);
        _host?.NotifyToast(msg, ok ? "success" : "danger");
    }

    private void OpenArtifact_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string path) return;
        var (ok, msg) = AppLauncher.OpenFile(path);
        _host?.NotifyToast(msg, ok ? "info" : "danger");
    }
}
