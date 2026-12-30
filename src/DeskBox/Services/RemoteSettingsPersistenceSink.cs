namespace DeskBox.Services;

/// <summary>
/// Settings-host persistence sink (batch 3b): ships every committed snapshot
/// to the main process over the settings IPC pipe instead of writing disk.
/// Cross-process by design — the caller holds the per-directory commit gate
/// while saving, and the main-side apply path takes the same gate in its own
/// process (see <see cref="ISettingsPersistenceSink"/> remarks).
/// </summary>
public sealed class RemoteSettingsPersistenceSink : ISettingsPersistenceSink
{
    private readonly SettingsIpcClient _client;

    public RemoteSettingsPersistenceSink(SettingsIpcClient client)
    {
        _client = client;
    }

    // Status queries travel in the same FIFO lane as commits. A reload
    // uses id zero and never advances the host's echo-suppression token.
    internal async Task<(Guid Revision, HostPreferenceStatus State)?> ReadPreferenceStatusAsync(long commitId)
    {
        var status = await _client.RequestAsync(SettingsIpcMethods.SettingsCommit,
            commitId + "\n" + HostPreferenceCommit.Status).ConfigureAwait(false);
        return status.Ok && HostPreferenceCommit.TryReadStatus(commitId, status.Payload,
            out var revision, out var live) ? (revision, live) : null;
    }

    public async Task<bool> SaveAsync(SettingsService owner, SettingsPersistenceCommit commit)
    {
        // A timeout can follow a successful durable write. Query through
        // the same FIFO method as the write, so this read cannot overtake
        // a still-running attempt. Only legacy peers use the old wire form.
        if (owner.NeedsPreferenceConfirmation)
        {
            var status = await ReadPreferenceStatusAsync(commit.CommitId).ConfigureAwait(false);
            if (status is not { } result || !owner.ConfirmHostWrite(result.Revision, result.State))
            {
                App.Log("[SettingsIpc] Cannot confirm the previous preference write. Draft retained.");
                return false;
            }
        }

        // Capture the live graph under the service lock after reconciliation.
        var (body, transaction) = owner.BeginHostWrite();
        string payload = commit.CommitId + "\n" + body;
        (bool ok, string? receipt, string? error) = await _client.RequestAsync(
            SettingsIpcMethods.SettingsCommit,
            payload).ConfigureAwait(false);
        if (ok)
        {
            bool confirmed = transaction is { } sent
                ? HostPreferenceCommit.TryReadStatus(commit.CommitId, receipt, out var revision, out var live) &&
                    revision == sent.Next && owner.ConfirmHostWrite(revision, live)
                : receipt == commit.CommitId.ToString();
            if (!confirmed)
            {
                App.Log("[SettingsIpc] Main process did not acknowledge the submitted settings.");
                return false;
            }
        }
        else
        {
            // Detailed reason stays in the log; the caller owns the
            // PersistenceFailed notification for the refusal path (deep
            // review R13, R12 debt ①).
            App.Log($"[SettingsIpc] Remote commit {commit.CommitId} refused: {error ?? "unknown"}");
        }

        return ok;
    }
}

/// <summary>
/// Main-side handlers for the settings-host pipe methods (batch 3b wires
/// ping and settings-commit; batch 3d extends the dispatch table).
/// </summary>
public static class SettingsIpcDispatch
{
    // Hosts predating preference receipts cannot validate a response
    // revision, but do check the snapshot request result before boot. Fail
    // the handshake there so the resident can open its own settings UI.
    // Standalone readers with no host-boot lifecycle can still read a
    // snapshot without negotiating write support.
    internal static (bool Ok, string? Payload, string? Error) SettingsSnapshot(
        SettingsService service, string? protocol, bool hostBoot) =>
        protocol == HostPreferenceCommit.Protocol || (!hostBoot && protocol is null)
            ? (true, service.SerializeCurrentSettings(), null)
            : (false, null, "Mismatched settings host. Use the resident settings window.");

    /// <summary>
    /// Applies a settings-commit payload ("commitId\nsettingsJson") to the
    /// main settings service.
    /// </summary>
    public static async Task<(bool Ok, string? Payload, string? Error)> SettingsCommitAsync(
        SettingsService service,
        string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return (false, null, "empty payload");
        }

        int separator = payload.IndexOf('\n');
        if (separator <= 0 || !long.TryParse(payload.AsSpan(0, separator), out long commitId))
        {
            return (false, null, "malformed payload");
        }

        string json = payload[(separator + 1)..];
        if (json == HostPreferenceCommit.Status)
            return service.DescribeHostWrite(commitId, requireStable: true) is { } status
                ? (true, status, null) : (false, null, "preferences are changing");
        if (!HostPreferenceCommit.TryUnwrap(ref json, out var transaction))
            return (false, null, "invalid preference revision");
        if (!await service.ApplyHostSnapshotAsync(json, transaction, fromPipe: true))
            return (false, null, "apply failed");
        // Untouched groups may have changed on the resident while this
        // request was in flight. Echo the actual values with the revision.
        return (true, transaction.HasValue
            ? service.DescribeHostWrite(commitId, requireStable: false) : commitId.ToString(), null);
    }
}
