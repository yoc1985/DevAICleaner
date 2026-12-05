using System.Collections.Immutable;
using System.Diagnostics;
using System.Security;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Windows.ApprovedRoots;

public enum ApprovedRootStatus { Ready, InvalidData, UnsupportedVersion, Unavailable, Conflict, Refused, Limit }

public sealed class ApprovedRootRow
{
    internal ApprovedRootRow(ApprovedRoot entry, bool isVerified) => (Entry, IsVerified) = (entry, isVerified);
    internal ApprovedRoot Entry { get; }
    public string Path => Entry.Path;
    public bool IsVerified { get; }
}

public sealed class ApprovedRootSnapshot
{
    internal ApprovedRootSnapshot(string location, RegistryRevision revision,
        ImmutableArray<ApprovedRootRow> rows, string? generalTemp) =>
        (Location, Revision, Rows, GeneralTemp) = (location, revision, rows, generalTemp);

    internal string Location { get; }
    internal RegistryRevision Revision { get; }
    public ImmutableArray<ApprovedRootRow> Rows { get; }
    public string? GeneralTemp { get; }
}

public sealed class ApprovedRootSelection
{
    internal ApprovedRootSelection(ApprovedRootSnapshot source, ApprovedRoot entry) => (Source, Entry) = (source, entry);
    internal ApprovedRootSnapshot Source { get; }
    internal ApprovedRoot Entry { get; }
    public string Path => Entry.Path;
    public bool IsFor(ApprovedRootRow row) => Entry == row.Entry;
    public bool IsVerifiedIn(ApprovedRootSnapshot? current) => current is not null &&
        Source.Location == current.Location && Source.Revision.Directory == current.Revision.Directory &&
        current.Rows.Any(row => row.IsVerified && IsFor(row));
}

public sealed record ApprovedRootResult(ApprovedRootStatus Status, ApprovedRootSnapshot? Snapshot = null);

internal readonly record struct DirectoryEvidence(FileIdentity Identity, long Created);
internal readonly record struct RegistryRevision(DirectoryEvidence? Directory, FileIdentity? File, string? Hash);

/// <summary>Manual-only saved inspection folders. Independent of rules, cleanup and agent grants.</summary>
public sealed class ApprovedRootRegistry
{
    private readonly ApprovedRootFile file;
    private readonly ScanProtectionContext? protection;

    /// <summary>Isolated composition: the caller supplies both the settings directory and host protections.</summary>
    public ApprovedRootRegistry(string settingsDirectory, ScanProtectionContext protection)
        : this(new ApprovedRootFile(settingsDirectory), protection ?? throw new ArgumentNullException(nameof(protection))) { }

    private ApprovedRootRegistry(ApprovedRootFile file, ScanProtectionContext? protection) =>
        (this.file, this.protection) = (file, protection);

    public static ApprovedRootRegistry ForCurrentUser() => new(new ApprovedRootFile(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "DevAICleaner")), null);

    public ApprovedRootResult Open(ScanSettings session, ApprovedRootSnapshot? previous = null,
        CancellationToken token = default) => Report(check =>
    {
        using var directory = file.OpenDirectory(check);
        var current = file.Read(directory, check);
        if (previous is not null && !Continues(previous, current.Revision))
            return new(ApprovedRootStatus.Conflict);
        var snapshot = Describe(current, session, check);
        check();
        return current.Revision == file.Read(directory, check).Revision
            ? new(ApprovedRootStatus.Ready, snapshot) : new(ApprovedRootStatus.Conflict);
    }, token);

    public ApprovedRootResult Approve(ApprovedRootSnapshot expected, string path, ScanSettings session,
        CancellationToken token = default) => Edit(expected, session, check =>
    {
        var validator = Validator(session, check);
        var root = validator?.OpenFolder(path, CleanMode.AiDev);
        return root is null ? null : new Approval(root, new ApprovedRoot(Guid.NewGuid(), path,
            root.Leaf.Identity, root.Leaf.Initial.Created));
    }, remove: null, token);

    public ApprovedRootResult Revoke(ApprovedRootSnapshot expected, ApprovedRootRow row, ScanSettings session,
        CancellationToken token = default) => expected.Rows.Contains(row)
        ? Edit(expected, session, approve: null, row.Entry, token) : new(ApprovedRootStatus.Conflict);

    public ApprovedRootSelection? Use(ApprovedRootSnapshot expected, ApprovedRootRow row, ScanSettings session,
        CancellationToken token = default)
    {
        if (!row.IsVerified || !expected.Rows.Contains(row))
            return null;
        var selection = new ApprovedRootSelection(expected, row.Entry);
        return CheckSelection(selection, session, exactRevision: true, token) ? selection : null;
    }

    public bool Verify(ApprovedRootSelection selection, ScanSettings session, CancellationToken token = default) =>
        CheckSelection(selection, session, exactRevision: false, token);

    private bool CheckSelection(ApprovedRootSelection selection, ScanSettings session, bool exactRevision,
        CancellationToken token) => Report(check =>
    {
        using var directory = file.OpenDirectory(check);
        var current = file.Read(directory, check);
        if (!Continues(selection.Source, current.Revision) ||
            exactRevision && current.Revision != selection.Source.Revision ||
            !current.Roots.Contains(selection.Entry))
            return new(ApprovedRootStatus.Conflict);
        // Keep the candidate's no-delete directory chain open until this observation
        // finishes; the scanner will open and compare its own anchor before traversal.
        using var root = Validator(session, check)?.OpenMatching(selection.Entry);
        if (root is null)
            return new(ApprovedRootStatus.Refused);
        check();
        if (current.Revision != file.Read(directory, check).Revision)
            return new(ApprovedRootStatus.Conflict);
        root.Leaf.GuardChain();
        return new(ApprovedRootStatus.Ready);
    }, token).Status == ApprovedRootStatus.Ready;

    private ApprovedRootResult Edit(ApprovedRootSnapshot expected, ScanSettings session, Func<Action, Approval?>? approve,
        ApprovedRoot? remove, CancellationToken token) => Report(check =>
    {
        if (!IsHere(expected))
            return new(ApprovedRootStatus.Conflict);
        using var directory = file.OpenDirectory(check);
        var before = file.Read(directory, check);
        if (before.Revision != expected.Revision)
            return new(ApprovedRootStatus.Conflict);
        using var approval = approve?.Invoke(check);
        if (approve is not null && approval is null)
            return new(ApprovedRootStatus.Refused);
        var entries = before.Roots;
        if (approval is not null)
        {
            if (entries.Any(entry => entry.Identity == approval.Entry.Identity ||
                entry.Path.Equals(approval.Entry.Path, StringComparison.OrdinalIgnoreCase)))
                return new(ApprovedRootStatus.Refused);
            if (entries.Length == ApprovedRootJson.MaxRoots)
                return new(ApprovedRootStatus.Limit);
            entries = ApprovedRootJson.Order(entries.Add(approval.Entry));
        }
        else
        {
            if (remove is null || !entries.Contains(remove))
                return new(ApprovedRootStatus.Conflict);
            entries = entries.Remove(remove);
        }

        using var newDirectory = directory is null ? file.CreateDirectory(check) : null;
        var target = directory ?? newDirectory!;
        // Creation may race another first writer. The lock protects the read/compare/publish
        // sequence; only a genuinely empty current revision may become the first write.
        var basis = before.Revision with { Directory = file.EvidenceOf(target) };
        var write = file.Write(target, basis, entries, () =>
        {
            check();
            if (approval is not null)
            {
                approval.Root.Leaf.GuardChain();
                if (Validator(session, check)?.Matches(approval.Entry) != true)
                    throw new ScanPolicyException(SkipReason.ProtectionUnavailable);
            }
        }, check);
        if (write is null)
            return new(ApprovedRootStatus.Conflict);

        // The commit already happened. Cancellation/timeouts of the subsequent presentation
        // must not be reported as a failed write; unverified rows cannot be used.
        try { return new(ApprovedRootStatus.Ready, Describe(new(write.Value, entries), session, check)); }
        catch (Exception ex) when (IsUnavailable(ex) || ex is OperationCanceledException)
        {
            return new(ApprovedRootStatus.Ready, new(file.Location, write.Value,
                [.. entries.Select(entry => new ApprovedRootRow(entry, false))], null));
        }
    }, token);

    private ApprovedRootSnapshot Describe(RegistryContents current, ScanSettings session, Action check)
    {
        var validator = Validator(session, check);
        var rows = current.Roots.Select(entry => new ApprovedRootRow(entry, validator?.Matches(entry) == true));
        using var temp = validator?.OpenFolder(validator.TempPath, CleanMode.General);
        return new(file.Location, current.Revision, [.. rows], temp?.Leaf.FullPath);
    }

    private ApprovedRootValidation? Validator(ScanSettings session, Action check) =>
        ApprovedRootValidation.TryCreate(protection, file.Location, session, check);

    private bool IsHere(ApprovedRootSnapshot snapshot) => snapshot.Location.Equals(file.Location, StringComparison.Ordinal);

    private bool Continues(ApprovedRootSnapshot previous, RegistryRevision current) => IsHere(previous)
        && (previous.Revision.Directory is null || previous.Revision.Directory == current.Directory)
        && (previous.Revision.File is null || current.File is not null);

    private static ApprovedRootResult Report(Func<Action, ApprovedRootResult> operation, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                throw new TimeoutException();
        }

        try { Check(); return operation(Check); }
        catch (UnsupportedApprovedRootVersionException) { return new(ApprovedRootStatus.UnsupportedVersion); }
        catch (JsonException) { return new(ApprovedRootStatus.InvalidData); }
        catch (ScanPolicyException) { return new(ApprovedRootStatus.Refused); }
        catch (Exception ex) when (IsUnavailable(ex)) { return new(ApprovedRootStatus.Unavailable); }
    }

    internal static bool IsUnavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ScanIoException or
            TimeoutException or PlatformNotSupportedException;

    private sealed record Approval(NodeChain Root, ApprovedRoot Entry) : IDisposable
    {
        public void Dispose() => Root.Dispose();
    }
}
