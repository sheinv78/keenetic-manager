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
    ResolverUnsupported,
    ResolverPreflight,
    ResolverNoChanges,
    ResolverRestored,
    RoutesRestored
}

public sealed class RouterException : Exception
{
    public RouterError Kind { get; }

    public RouterException(RouterError kind, string message) : base(message) => Kind = kind;
}
