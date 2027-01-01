using System.Text.RegularExpressions;
using Umpk.Client.Events;
using Umpk.Text;

namespace Mcc.BotServer.Bots;

internal sealed record AutoTpAcceptConfig
{
    public const int MinDelayMs = 0;
    public const int MaxDelayMs = 60_000;

    public bool Enabled { get; init; } = true;
    public bool AcceptTpahere { get; init; } = true;
    public IReadOnlyList<string> AllowList { get; init; } = [];
    public int DelayMs { get; init; }
}

/// <summary>
/// Automatically accepts incoming <c>/tpa</c> and optionally <c>/tpahere</c> requests from
/// server-side teleport mods such as Fabric Essential Commands.
/// </summary>
internal sealed partial class AutoTpAccept : IAsyncDisposable
{
    internal enum RequestKind
    {
        Unknown = 0,
        Tpa = 1,
        TpaHere = 2,
    }

    private sealed class PendingRequest
    {
        public required RequestKind Kind { get; init; }
        public string? Sender { get; init; }
        public required DateTimeOffset ReceivedAt { get; init; }
        public CancellationTokenSource? FallbackCts { get; set; }
    }

    private static readonly TimeSpan PendingHeaderTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultFallbackDelay = TimeSpan.FromMilliseconds(1200);

    private readonly AutoTpAcceptConfig _config;
    private readonly HashSet<string> _allowList;
    private readonly Func<string, CancellationToken, Task> _sendCommand;
    private readonly Action<string> _log;
    private readonly TimeSpan _fallbackDelay;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _gate = new();
    private readonly List<PendingRequest> _pendingRequests = [];
    private readonly Dictionary<string, DateTimeOffset> _recentAccepts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _inflightTasks = [];

    private bool _disposed;

    public AutoTpAccept(
        AutoTpAcceptConfig config,
        Func<string, CancellationToken, Task> sendCommand,
        Action<string> log,
        TimeSpan? fallbackDelay = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(sendCommand);
        ArgumentNullException.ThrowIfNull(log);

        _config = config;
        _sendCommand = sendCommand;
        _log = log;
        _fallbackDelay = fallbackDelay ?? DefaultFallbackDelay;
        _allowList = new HashSet<string>(
            config.AllowList
                .Select(name => name.Trim())
                .Where(name => name.Length > 0),
            StringComparer.OrdinalIgnoreCase);
    }

    public void HandleMessage(ChatMessageReceived message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!_config.Enabled)
            return;

        // Ignore player-authored chat so messages cannot spoof teleport requests.
        if (message.Category == ChatCategory.Player)
            return;

        if (TryExtractClickAcceptTarget(message.Message, out string clickTarget))
        {
            RequestKind kind = ConsumeMatchingPendingKind(clickTarget);
            if (kind == RequestKind.TpaHere && !_config.AcceptTpahere)
            {
                _log($"[AutoTpAccept] Skipped /tpahere from {clickTarget}");
                return;
            }

            ScheduleAccept(clickTarget);
            return;
        }

        if (TryClassifyComponent(message.Message, out RequestKind headerKind, out string? sender))
        {
            PendingRequest? entry = null;
            CancellationTokenSource? fallbackCts = null;
            CancellationToken fallbackToken = CancellationToken.None;

            lock (_gate)
            {
                if (_disposed)
                    return;

                DateTimeOffset now = DateTimeOffset.UtcNow;
                PruneExpiredPendingLocked(now);

                entry = new PendingRequest
                {
                    Kind = headerKind,
                    Sender = sender,
                    ReceivedAt = now,
                };

                if (sender is not null)
                {
                    for (int i = _pendingRequests.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(_pendingRequests[i].Sender, sender, StringComparison.OrdinalIgnoreCase))
                        {
                            CancelAndDisposeFallback(_pendingRequests[i]);
                            _pendingRequests.RemoveAt(i);
                        }
                    }
                }

                bool shouldAccept = headerKind == RequestKind.Tpa
                    || (headerKind == RequestKind.TpaHere && _config.AcceptTpahere);

                if (shouldAccept && sender is not null && IsValidPlayerName(sender))
                {
                    fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    entry.FallbackCts = fallbackCts;
                    fallbackToken = fallbackCts.Token;
                }

                _pendingRequests.Add(entry);
            }

            if (entry is not null && fallbackCts is not null && sender is not null)
                TrackTask(RunFallbackAcceptAsync(entry, sender, fallbackToken));
        }
    }

    internal static bool TryExtractClickAcceptTarget(Component component, out string player)
    {
        ArgumentNullException.ThrowIfNull(component);

        IReadOnlyList<StyledRun> runs = ComponentFlattener.Flatten(component);
        foreach (StyledRun run in runs)
        {
            ClickEvent? click = run.ClickEvent;
            if (click is null || click.Action != ClickEventAction.RunCommand)
                continue;

            Match match = ClickAcceptRegex().Match(click.Value.Trim());
            if (match.Success)
            {
                player = match.Groups[1].Value;
                return true;
            }
        }

        player = string.Empty;
        return false;
    }

    internal static bool TryClassifyComponent(Component component, out RequestKind kind, out string? sender)
    {
        // Support Essential Commands translation keys even without a loaded client language pack.
        if (TryClassifyTranslatable(component, out kind, out sender))
            return true;

        string plain = component.ToPlainText();
        return TryClassifyRequestMessage(plain, out kind, out sender);
    }

    private static bool TryClassifyTranslatable(Component component, out RequestKind kind, out string? sender)
    {
        if (component.Content is TranslatableContent tr)
        {
            if (string.Equals(tr.Key, "cmd.tpaskhere.receive", StringComparison.OrdinalIgnoreCase))
            {
                kind = RequestKind.TpaHere;
                sender = tr.Args.Count > 0 ? ExtractSenderToken(tr.Args[0].ToPlainText()) : null;
                return true;
            }

            if (string.Equals(tr.Key, "cmd.tpask.receive", StringComparison.OrdinalIgnoreCase))
            {
                kind = RequestKind.Tpa;
                sender = tr.Args.Count > 0 ? ExtractSenderToken(tr.Args[0].ToPlainText()) : null;
                return true;
            }
        }

        foreach (Component child in component.Children)
        {
            if (TryClassifyTranslatable(child, out kind, out sender))
                return true;
        }

        kind = RequestKind.Unknown;
        sender = null;
        return false;
    }

    internal static bool TryClassifyRequestMessage(string plainText, out RequestKind kind, out string? sender)
    {
        if (!string.IsNullOrWhiteSpace(plainText))
        {
            string firstLine = plainText.TrimStart();
            int newline = firstLine.IndexOfAny(['\r', '\n']);
            if (newline >= 0)
                firstLine = firstLine[..newline];
            firstLine = firstLine.Trim();

            if (TryMatch(EnTpaHereRegex(), firstLine, RequestKind.TpaHere, out kind, out sender)) return true;
            if (TryMatch(EnTpaRegex(), firstLine, RequestKind.Tpa, out kind, out sender)) return true;
            if (TryMatch(ZhCnTpaHereRegex(), firstLine, RequestKind.TpaHere, out kind, out sender)) return true;
            if (TryMatch(ZhCnTpaRegex(), firstLine, RequestKind.Tpa, out kind, out sender)) return true;
            if (TryMatch(ZhTwTpaHereRegex(), firstLine, RequestKind.TpaHere, out kind, out sender)) return true;
            if (TryMatch(ZhTwTpaRegex(), firstLine, RequestKind.Tpa, out kind, out sender)) return true;
        }

        kind = RequestKind.Unknown;
        sender = null;
        return false;
    }

    private static bool TryMatch(Regex regex, string line, RequestKind matchKind, out RequestKind kind, out string? sender)
    {
        Match m = regex.Match(line);
        if (m.Success)
        {
            kind = matchKind;
            sender = ExtractSenderToken(m.Groups[1].Value);
            return true;
        }

        kind = RequestKind.Unknown;
        sender = null;
        return false;
    }

    private RequestKind ConsumeMatchingPendingKind(string clickTarget)
    {
        lock (_gate)
        {
            PruneExpiredPendingLocked(DateTimeOffset.UtcNow);
            if (_pendingRequests.Count == 0)
                return RequestKind.Unknown;

            int index = _pendingRequests.FindIndex(
                p => p.Sender is not null && string.Equals(p.Sender, clickTarget, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
                index = _pendingRequests.FindLastIndex(p => p.Sender is null);

            if (index < 0)
                index = 0;

            PendingRequest matched = _pendingRequests[index];
            _pendingRequests.RemoveAt(index);
            CancelAndDisposeFallback(matched);
            return matched.Kind;
        }
    }

    private void PruneExpiredPendingLocked(DateTimeOffset now)
    {
        for (int i = _pendingRequests.Count - 1; i >= 0; i--)
        {
            if (now - _pendingRequests[i].ReceivedAt > PendingHeaderTtl)
            {
                CancelAndDisposeFallback(_pendingRequests[i]);
                _pendingRequests.RemoveAt(i);
            }
        }
    }

    private static void CancelAndDisposeFallback(PendingRequest entry)
    {
        CancellationTokenSource? cts = entry.FallbackCts;
        if (cts is null)
            return;

        entry.FallbackCts = null;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private async Task RunFallbackAcceptAsync(PendingRequest entry, string sender, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_fallbackDelay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        bool shouldRun = false;
        lock (_gate)
        {
            int index = _pendingRequests.IndexOf(entry);
            if (!_disposed && index >= 0)
            {
                _pendingRequests.RemoveAt(index);
                CancelAndDisposeFallback(entry);
                shouldRun = true;
            }
        }

        if (shouldRun)
            ScheduleAccept(sender);
    }

    private void ScheduleAccept(string player)
    {
        if (!IsValidPlayerName(player))
            return;

        if (_allowList.Count > 0 && !_allowList.Contains(player))
        {
            _log($"[AutoTpAccept] Skipped {player} (not in allowlist)");
            return;
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_recentAccepts.Count >= 16)
            {
                List<string>? expired = null;
                foreach ((string name, DateTimeOffset at) in _recentAccepts)
                {
                    if (now - at >= DedupeWindow)
                    {
                        expired ??= [];
                        expired.Add(name);
                    }
                }
                if (expired is not null)
                {
                    foreach (string name in expired)
                        _recentAccepts.Remove(name);
                }
            }

            if (_recentAccepts.TryGetValue(player, out DateTimeOffset last) && now - last < DedupeWindow)
                return;

            _recentAccepts[player] = now;
        }

        TrackTask(AcceptAfterDelayAsync(player, _cts.Token));
    }

    private async Task AcceptAfterDelayAsync(string player, CancellationToken ct)
    {
        bool gateAcquired = false;
        try
        {
            int delay = Math.Clamp(_config.DelayMs, AutoTpAcceptConfig.MinDelayMs, AutoTpAcceptConfig.MaxDelayMs);
            if (delay > 0)
                await Task.Delay(delay, ct).ConfigureAwait(false);

            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            await _sendCommand($"/tpaccept {player}", ct).ConfigureAwait(false);
            _log($"[AutoTpAccept] Accepted teleport request from {player}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"[AutoTpAccept] Failed to accept {player}: {ex.Message}");
        }
        finally
        {
            if (gateAcquired)
            {
                try { _sendGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void TrackTask(Task task)
    {
        lock (_gate)
        {
            if (!_disposed)
                _inflightTasks.Add(task);
        }

        _ = task.ContinueWith(
            t =>
            {
                lock (_gate)
                {
                    _inflightTasks.Remove(t);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (PendingRequest entry in _pendingRequests)
                CancelAndDisposeFallback(entry);
            _pendingRequests.Clear();
            pending = [.. _inflightTasks];
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _sendGate.Dispose();
        _cts.Dispose();
    }

    private static string? ExtractSenderToken(string raw)
    {
        string trimmed = raw.Trim();
        return IsValidPlayerName(trimmed) ? trimmed : null;
    }

    private static bool IsValidPlayerName(string value) => PlayerNameRegex().IsMatch(value);

    [GeneratedRegex(@"^/?tpaccept\s+([A-Za-z0-9_.]{1,32})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClickAcceptRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlayerNameRegex();

    [GeneratedRegex(@"^(.+?)\s+has requested to teleport to you\.$", RegexOptions.CultureInvariant)]
    private static partial Regex EnTpaRegex();

    [GeneratedRegex(@"^(.+?)\s+has requested that you teleport to them\.$", RegexOptions.CultureInvariant)]
    private static partial Regex EnTpaHereRegex();

    [GeneratedRegex(@"^(.+?)\s*请求传送到你这里。?$", RegexOptions.CultureInvariant)]
    private static partial Regex ZhCnTpaRegex();

    [GeneratedRegex(@"^(.+?)\s*请求你传送到对方。?$", RegexOptions.CultureInvariant)]
    private static partial Regex ZhCnTpaHereRegex();

    [GeneratedRegex(@"^(.+?)\s*請求傳送到你這裡。?$", RegexOptions.CultureInvariant)]
    private static partial Regex ZhTwTpaRegex();

    [GeneratedRegex(@"^(.+?)\s*請求你傳送到他那裡。?$", RegexOptions.CultureInvariant)]
    private static partial Regex ZhTwTpaHereRegex();
}
