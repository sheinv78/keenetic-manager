using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    // KeeneticOS 5.2, https://github.com/Eralde/rci-tools/blob/main/docs/AUTH.md
    private sealed record Ndw4Parameters(string Salt, int Iterations, int MemoryKiB);

    // Как в JSON.stringify, передаём '+' в Base64 без замены на \u002B.
    // Только для тела application/json при входе, не для вывода в HTML.
    private static readonly JsonSerializerOptions Ndw4Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // В диагностике только шаг, статус HTTP и известное клиенту имя поля.
    private static RouterException InvalidNdw4(int phase, string field, HttpStatusCode status = HttpStatusCode.Unauthorized,
        Ndw4Issue issue = Ndw4Issue.Invalid) =>
        new(RouterError.InvalidResponse, "Invalid NDW4 authentication response.")
        {
            LoginStep = LoginStep.Ndw4,
            Ndw4Failure = new(phase, field, (int)status, issue)
        };

    private static string? Ndw4Offer(HttpResponseMessage response, int phase)
    {
        const string scheme = "x-ndw4-interactive";
        // Встречаются как отдельные строки WWW-Authenticate, так и обе схемы в одной.
        if (!response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var headers)) return null;
        string? selected = null;
        foreach (var header in headers)
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!part.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ||
                part.Length > scheme.Length && !char.IsWhiteSpace(part[scheme.Length])) continue;
            // Заголовок не должен менять адрес назначения даже в пределах одного сервера.
            const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var endpoints = Regex.Count(part, @"\sendpoint\s*=", flags);
            if (selected != null || endpoints > 1 || phase == 0 && endpoints == 0 ||
                endpoints == 1 && !Regex.IsMatch(part, """\sendpoint\s*=\s*"/auth"(?=\s|$)""", flags))
                throw InvalidNdw4(phase, "WWW-Authenticate · endpoint");
            selected = part;
        }
        return selected;
    }

    private static string? Ndw4Realm(HttpResponseMessage challenge)
    {
        if (Ndw4Offer(challenge, 0) is not { } offer) return null;
        if (!challenge.Headers.TryGetValues("X-NDM-Realm", out var values))
            return Regex.Match(offer, "\\srealm=\"([^\"]*)\"").Groups[1].Value;
        if (values.Take(2).ToArray() is not [var realm] || string.IsNullOrWhiteSpace(realm))
            throw InvalidNdw4(0, "X-NDM-Realm");
        return realm;
    }

    private static JsonElement Ndw4Data(HttpResponseMessage response, int phase, bool cookieChanged = false)
    {
        string source = "X-NDM-Data";
        RouterException NoData(Ndw4Issue issue) => InvalidNdw4(phase, source, response.StatusCode,
            cookieChanged && issue is Ndw4Issue.Missing or Ndw4Issue.OfferWithoutData or Ndw4Issue.Empty
                ? Ndw4Issue.ChangedCookie : issue);
        string encoded;
        if (response.Headers.NonValidated.TryGetValues(source, out var values))
        {
            if (values.Take(2).ToArray() is not [var single])
                throw NoData(Ndw4Issue.Duplicate);
            encoded = single;
        }
        else
        {
            if (phase == 3) return default;
            // KeenDNS дублирует данные в предложении NDW4 этого же ответа.
            // Берём копию только при отсутствии основного заголовка.
            if (Ndw4Offer(response, phase) is not { } offer)
                throw NoData(Ndw4Issue.Missing);
            source = "WWW-Authenticate · data";
            const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            int count = Regex.Count(offer, @"\sdata\s*=", flags);
            if (count == 0)
            {
                // Только повторное предложение /auth без данных допускает новый сеанс.
                // Не путать его с отказом или полем data за запятой в том же заголовке.
                var repeated = Regex.IsMatch(offer, """\sendpoint\s*=\s*"/auth"(?=\s|$)""", flags) &&
                    response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var headers) &&
                    !headers.Any(h => Regex.IsMatch(h, @"(?:^|[\s,])(?:error|e|data)\s*=", flags));
                throw NoData(repeated ? Ndw4Issue.OfferWithoutData : Ndw4Issue.Missing);
            }
            if (count != 1) throw NoData(Ndw4Issue.Duplicate);
            var data = Regex.Match(offer, """\sdata\s*=\s*"([^"]*)"(?=\s|$)""", flags);
            if (!data.Success) throw InvalidNdw4(phase, source, response.StatusCode);
            encoded = data.Groups[1].Value;
        }

        if (string.IsNullOrWhiteSpace(encoded)) throw NoData(Ndw4Issue.Empty);
        if (encoded.Length > 16384) throw InvalidNdw4(phase, source, response.StatusCode);
        JsonElement result;
        try
        {
            result = JsonElement.Parse(Convert.FromBase64String(encoded),
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        }
        catch (FormatException) { throw InvalidNdw4(phase, $"{source} · Base64", response.StatusCode); }
        catch (JsonException) { throw InvalidNdw4(phase, $"{source} · JSON", response.StatusCode); }
        if (result.ValueKind != JsonValueKind.Object)
            throw InvalidNdw4(phase, $"{source} · JSON", response.StatusCode);
        if (phase != 3 && !result.EnumerateObject().Any()) throw NoData(Ndw4Issue.Empty);
        return result;
    }

    private string? CheckNdw4Cookie(Uri uri)
    {
        // Проверяем применимость cookie к /auth с учётом срока, домена, пути и HTTPS.
        // Заголовок Cookie по-прежнему отправляет сам HttpClientHandler.
        string? cookie = sessionCookies?.GetCookieHeader(uri);
        if (cookie == "") throw InvalidNdw4(0, "Set-Cookie", issue: Ndw4Issue.NoCookie);
        return cookie;
    }

    private async Task AuthenticateNdw4Async(Uri uri, string realm, string login, string? password, CancellationToken token)
    {
        var existing = sessionKey;
        if (password == null && (existing?.Ndw4 == null || existing.Realm != realm || existing.Username != login))
            throw new RouterException(RouterError.AuthenticationFailed, "The authentication context changed.");

        var firstNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var challenge = await ExchangeAsync(1, new { login, nonce = firstNonce }).ConfigureAwait(false);
        string nonce = Field(1, challenge, "nonce");
        if (!nonce.StartsWith(firstNonce, StringComparison.Ordinal) || nonce.Length <= firstNonce.Length ||
            nonce.Length > 512 || nonce.Any(c => c is < '!' or > '~' or ',' or ';'))
            throw InvalidNdw4(1, "nonce");
        string saltText = Field(1, challenge, "salt");
        byte[] salt = Decode(1, "salt", saltText, 16);
        var (iterations, iterText) = Cost(challenge, "iter", 1, 64);
        var (memory, memoryText) = Cost(challenge, "memcost", 8, 262144);
        var parameters = new Ndw4Parameters(saltText, iterations, memory);
        // Параметры входят в подписываемое сообщение в исходном виде, включая ведущие нули.
        string message = $"login1={login},nonce1={firstNonce};iter2={iterText},memcost2={memoryText}," +
            $"nonce2={nonce},salt2={saltText};login3={login},nonce3={nonce}";

        if (password == null && existing!.Ndw4 != parameters)
            throw new RouterException(RouterError.AuthenticationFailed, "The authentication parameters changed.");
        byte[] derived = password == null ? existing!.Digest :
            await Task.Run(() => DeriveNdw4Key(password, salt, parameters), token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            using var keys = new Ndw4Keys(derived);
            var reply = await ExchangeAsync(2, new { login, nonce, proof = keys.Proof(message) }).ConfigureAwait(false);
            string signature = Field(2, reply, "signature");
            if (!keys.Verify(message, Decode(2, "signature", signature, 64)))
                throw new RouterException(RouterError.AuthenticationFailed, "NDW4 server verification failed.")
                {
                    LoginStep = LoginStep.Ndw4Signature,
                    Ndw4Failure = new(2, "signature", (int)HttpStatusCode.Unauthorized)
                };

            await ExchangeAsync(3, new Dictionary<string, string>
            {
                ["login"] = login, ["nonce"] = nonce,
                ["signature-proof"] = keys.Proof($"{message};signature4={signature}")
            }).ConfigureAwait(false);
            if (password != null) sessionKey = new SessionKey(login, realm, derived, parameters);
        }
        finally
        {
            if (password != null && sessionKey?.Digest != derived) CryptographicOperations.ZeroMemory(derived);
        }

        async Task<JsonElement> ExchangeAsync(int phase, object body)
        {
            bool final = phase == 3;
            var cookie = phase == 1 ? CheckNdw4Cookie(uri) : null;
            using var response = await PostBufferedJsonAsync(uri, body, token, Ndw4Json).ConfigureAwait(false);
            // В двух промежуточных ответах 401 передаются данные следующего шага.
            if (response.StatusCode == HttpStatusCode.Forbidden) EnsureSuccess(response, LoginStep.Ndw4);
            if (final && response.StatusCode == HttpStatusCode.Unauthorized) throw Rejected("POST /auth");
            if (response.StatusCode != (final ? HttpStatusCode.OK : HttpStatusCode.Unauthorized))
                throw InvalidNdw4(phase, "POST /auth", response.StatusCode);
            var data = Ndw4Data(response, phase, cookie != null && cookie != sessionCookies!.GetCookieHeader(uri));
            if (data.ValueKind == JsonValueKind.Undefined) return default;
            foreach (var key in new[] { "error", "e" })
                if (data.TryGetProperty(key, out var error) && error.ValueKind != JsonValueKind.Null &&
                    !(error.ValueKind == JsonValueKind.String && error.GetString() == "")) throw Rejected(key);
            return data;

            RouterException Rejected(string field) => new(RouterError.AuthenticationFailed,
                "The router rejected NDW4 authentication.")
            {
                LoginStep = LoginStep.Ndw4,
                Ndw4Failure = new(phase, field, (int)response.StatusCode)
            };
        }

        static string Field(int phase, JsonElement data, string key) =>
            data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text ? text : throw InvalidNdw4(phase, key);

        static byte[] Decode(int phase, string key, string value, int size)
        {
            byte[] bytes = new byte[size];
            if (value.Length != 4 * ((size + 2) / 3) ||
                !Convert.TryFromBase64String(value, bytes, out var written) || written != size)
                throw InvalidNdw4(phase, $"{key} · Base64");
            return bytes;
        }

        static (int Value, string Raw) Cost(JsonElement data, string name, int min, int max)
        {
            if (!data.TryGetProperty(name, out var field)) throw InvalidNdw4(1, name);
            var raw = field.ValueKind == JsonValueKind.String ? field.GetString() : field.GetRawText();
            if (string.IsNullOrEmpty(raw) || !raw.All(char.IsAsciiDigit) ||
                !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int cost) || cost < min || cost > max)
                throw InvalidNdw4(1, name);
            return (cost, raw);
        }
    }

    private static byte[] DeriveNdw4Key(string password, byte[] salt, Ndw4Parameters parameters)
    {
        var generator = new Argon2BytesGenerator();
        generator.Init(new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13).WithParallelism(1).WithSalt(salt)
            .WithIterations(parameters.Iterations).WithMemoryAsKB(parameters.MemoryKiB).Build());
        byte[] input = Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] key = new byte[64];
            generator.GenerateBytes(input, key);
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    // SHA3 из той же библиотеки работает и в версиях Windows без системного SHA3.
    private sealed class Ndw4Keys : IDisposable
    {
        private readonly byte[] clientKey;
        private readonly byte[] storedKey = new byte[64];
        private readonly byte[] serverKey;

        public Ndw4Keys(byte[] derived)
        {
            clientKey = Mac(derived, "NDW4 Interactive Client Key");
            serverKey = Mac(derived, "NDW4 Interactive Server Key");
            var hash = new Sha3Digest(512);
            hash.BlockUpdate(clientKey, 0, clientKey.Length);
            hash.DoFinal(storedKey, 0);
        }

        private static byte[] Mac(byte[] key, string text)
        {
            var hmac = new HMac(new Sha3Digest(512));
            hmac.Init(new KeyParameter(key));
            var input = Encoding.UTF8.GetBytes(text);
            hmac.BlockUpdate(input, 0, input.Length);
            byte[] output = new byte[64];
            hmac.DoFinal(output, 0);
            return output;
        }

        public string Proof(string message)
        {
            byte[] proof = Mac(storedKey, message);
            for (int i = 0; i < proof.Length; i++) proof[i] ^= clientKey[i];
            return Convert.ToBase64String(proof);
        }

        public bool Verify(string message, byte[] signature) =>
            CryptographicOperations.FixedTimeEquals(Mac(serverKey, message), signature);

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(clientKey);
            CryptographicOperations.ZeroMemory(storedKey);
            CryptographicOperations.ZeroMemory(serverKey);
        }
    }
}
