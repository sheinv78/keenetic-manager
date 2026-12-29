using System.Net;
using System.Security.Cryptography;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    // Only this client's origin and the realm from the original login may reuse the digest.
    private sealed class SessionKey(string username, string realm, byte[] digest, Ndw4Parameters? ndw4 = null)
    {
        public string Username => username;
        public string Realm => realm;
        public byte[] Digest => digest;
        public Ndw4Parameters? Ndw4 => ndw4;
    }

    private SessionKey? sessionKey;
    private volatile bool sessionEstablished;
    private readonly SemaphoreSlim renewal = new(1, 1);
    private int generation;

    public event Action? SessionExpired;

    private void ClearSession()
    {
        sessionEstablished = false;
        if (Interlocked.Exchange(ref sessionKey, null) is { } key)
            CryptographicOperations.ZeroMemory(key.Digest);
    }

    private Task<HttpResponseMessage> ReadAsync(string path, CancellationToken token,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead) =>
        ReadWithSessionAsync(() => client.GetAsync(new Uri(baseAddress, path), completion, token), token);

    // Only idempotent reads opt in. Never replay a configuration command or a tunnel probe.
    private async Task<HttpResponseMessage> ReadWithSessionAsync(Func<Task<HttpResponseMessage>> read, CancellationToken token)
    {
        int observed = Volatile.Read(ref generation);
        var response = await read().ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !sessionEstablished) return response;
        response.Dispose();

        await renewal.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!sessionEstablished || sessionKey is not { } key) throw Expired();
            if (generation == observed)
            {
                // Concurrent reads that saw the same expired cookie share one login.
                await AuthenticateAsync(key.Username, null, token).ConfigureAwait(false);
                Interlocked.Increment(ref generation);
            }
            token.ThrowIfCancellationRequested();
            var retry = await read().ConfigureAwait(false);
            if (retry.StatusCode != HttpStatusCode.Unauthorized) return retry;
            retry.Dispose();
            throw Expired();
        }
        catch (RouterException ex) when (ex.Kind is RouterError.AuthenticationFailed or RouterError.AccessDenied
            or RouterError.UnsupportedProtocol or RouterError.InvalidResponse)
        {
            if (sessionEstablished)
            {
                ClearSession();
                SessionExpired?.Invoke();
            }
            throw Expired();
        }
        finally { renewal.Release(); }

        static RouterException Expired() => new(RouterError.AuthenticationFailed, "The router session has expired.");
    }
}
