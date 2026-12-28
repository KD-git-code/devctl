using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DevCtl.UI.Services;

/// <summary>
/// Enforces single-instance execution per Windows user session via a Local\ Mutex
/// and a PipeOptions.CurrentUserOnly Named Pipe that forwards allowlisted deep-link
/// arguments (--view, --project, --tab) to the already-running DevCtl.UI window.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\DevCtl_Workstation_SingleInstance_v1";
    private const int MaxPayloadBytes = 1024;

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private bool _isPrimary;

    private static string PipeName => $"DevCtl_Workstation_IPC_v1_{SanitizeUser(Environment.UserName)}";

    public bool TryAcquirePrimary()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        _isPrimary = createdNew;
        return createdNew;
    }

    public static bool SignalRunningInstance(string[] rawArgs)
    {
        try
        {
            // Forward strictly allowlisted navigation flags only
            var filtered = FilterAllowlistedArgs(rawArgs);
            var payload = JsonSerializer.Serialize(filtered);
            var bytes = Encoding.UTF8.GetBytes(payload + "\n");
            if (bytes.Length > MaxPayloadBytes)
                bytes = Encoding.UTF8.GetBytes("[]\n");

            using var client = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 1200);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartListening(Action<string[]> onActivated)
    {
        if (!_isPrimary) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: MaxPayloadBytes, leaveOpen: true);
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var args = Array.Empty<string>();
                    if (!string.IsNullOrWhiteSpace(line) && line.Length <= MaxPayloadBytes)
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<string[]>(line);
                            if (parsed is not null)
                                args = FilterAllowlistedArgs(parsed);
                        }
                        catch { }
                    }
                    onActivated(args);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }, ct);
    }

    public static string[] FilterAllowlistedArgs(string[] rawArgs)
    {
        var list = new List<string>();
        for (int i = 0; i < rawArgs.Length - 1; i++)
        {
            if (rawArgs[i].Equals("--view", StringComparison.OrdinalIgnoreCase)
                || rawArgs[i].Equals("--project", StringComparison.OrdinalIgnoreCase)
                || rawArgs[i].Equals("--tab", StringComparison.OrdinalIgnoreCase))
            {
                var val = rawArgs[++i].Trim();
                if (!string.IsNullOrEmpty(val) && val.Length <= 80)
                {
                    list.Add(rawArgs[i - 1].ToLowerInvariant());
                    list.Add(val);
                }
            }
        }
        return list.ToArray();
    }

    private static string SanitizeUser(string user)
        => new string(user.Where(char.IsLetterOrDigit).ToArray());

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        if (_isPrimary && _mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
    }
}
