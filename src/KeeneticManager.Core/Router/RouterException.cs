namespace KeeneticManager.Core.Router;

public enum RouterError
{
    InvalidAddress,
    AuthenticationFailed,
    AccessDenied,
    UnsupportedProtocol,
    InvalidResponse,
    CertificateError,
    Unreachable,
    Timeout,
    StateMismatch,
    CommandFailed,
    TunnelUnavailable,
    TransferRestored,
    ZonePreflight,
    ZoneRestored,
    DnsRoutesRestored,
    ResolverUnsupported,
    ResolverPreflight,
    ResolverNoChanges,
    ResolverRestored,
    RoutesRestored,
    RouteCommandUnsupported,
    JournalUnavailable,
    WireGuardAscUnsupported,
    TunnelRemovalRestored,
    FailSafeUnavailable,
    FailSafePending,
    RemoteCheckFailed,
    NameResolutionFailed
}

public enum DnsFailure { Command, Configuration, Proxy, Query, Traffic, Cached, Counters, Timeout }

internal enum LoginStep { Challenge, Submit, Ndw2Selected, Ndw4, Ndw4Signature, Startup }
internal enum StartupIssue { Html, Json, Empty, Binary, Encoding, TooLarge }
internal enum Ndw4Issue { Invalid, NoCookie, ChangedCookie, Missing, OfferWithoutData, Empty, Duplicate }
internal sealed record Ndw4Failure(int Phase, string Field, int StatusCode, Ndw4Issue Issue = Ndw4Issue.Invalid);
internal enum SnapshotConflict { SavedChanged, UnsavedChanges, InitialDifference, DuplicateTunnel }
internal enum PlanRead { Startup, Running, Routes, Interfaces, FailSafe, FirmwareVersion, ComponentStatus, ComponentList }
internal enum SnapshotDetail { None, Indentation, Spacing, LetterCase, PortRole, InterfaceReference }
internal sealed record SnapshotLocation(int? Line, string Command);
internal sealed record SnapshotDifference(SnapshotLocation? Before, SnapshotLocation? After, SnapshotDetail Detail = SnapshotDetail.None);
internal enum CommandIssue { Rejected, Warning, InvalidStatus, BatchFormat, BatchCount }
internal sealed record CommandFailure(CommandIssue Issue, int? Index = null, int? Received = null, string? Code = null);

public sealed class RouterException : Exception
{
    public RouterError Kind { get; }
    internal PlanRead? ReadStep { get; set; }
    internal int? HttpStatus { get; init; }
    internal RouterError? RemoteFailure { get; init; }
    internal FailSafeIssue? FailSafeIssue { get; init; }
    internal LoginStep? LoginStep { get; init; }
    internal StartupIssue? StartupIssue { get; init; }
    internal Ndw4Failure? Ndw4Failure { get; init; }
    internal SnapshotConflict? Conflict { get; init; }
    internal SnapshotDifference? Difference { get; init; }
    internal CommandFailure? CommandFailure { get; init; }
    public string? WireGuardSetting { get; internal init; }
    public DnsFailure? DnsFailure { get; internal init; }

    public RouterException(RouterError kind, string message) : base(message) => Kind = kind;
}
