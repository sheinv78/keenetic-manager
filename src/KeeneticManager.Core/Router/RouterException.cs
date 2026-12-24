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
    TunnelRemovalRestored
}

public enum DnsFailure { Command, Configuration, Proxy, Query, Traffic, Cached, Counters, Timeout }

internal enum SnapshotConflict { SavedChanged, UnsavedChanges, DuplicateTunnel }

public sealed class RouterException : Exception
{
    public RouterError Kind { get; }
    internal SnapshotConflict? Conflict { get; init; }
    public string? WireGuardSetting { get; internal init; }
    public DnsFailure? DnsFailure { get; internal init; }

    public RouterException(RouterError kind, string message) : base(message) => Kind = kind;
}
