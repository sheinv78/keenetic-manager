using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Desktop;

internal sealed class RouterLogin(string address, string username, string password)
{
    public string Address { get; } = address;
    public string Username { get; } = username;
    public string Password { get; } = password;
}

internal interface IReconnectStore
{
    bool Exists { get; }
    bool AutoRestore { get; }
    void SetAutoRestore(bool enabled);
    Task<RouterLogin> LoadAsync(CancellationToken token);
    Task SaveAsync(RouterLogin login, CancellationToken token);
    Task ForgetAsync();
}

internal sealed class ReconnectStore(string markerPath) : IReconnectStore
{
    private readonly string mutexName = "KeeneticManager.Resume." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(markerPath))));
    private string? loadedId;
    public bool Exists => File.Exists(markerPath);
    // В ранних версиях файл содержал только идентификатор активного профиля.
    private const string PausedSuffix = "\npaused";
    private static string ProfileId(string marker) =>
        marker.EndsWith(PausedSuffix, StringComparison.Ordinal) ? marker[..^PausedSuffix.Length] : marker;

    public bool AutoRestore => WithMarker(() => Exists && !File.ReadAllText(markerPath).EndsWith(PausedSuffix, StringComparison.Ordinal));

    public void SetAutoRestore(bool enabled)
    {
        WithMarker(() =>
        {
            if (loadedId == null || !Exists) return false;
            var previous = File.ReadAllText(markerPath);
            if (ProfileId(previous) != loadedId) return false;
            var next = enabled ? loadedId : loadedId + PausedSuffix;
            if (previous != next)
            {
                var temporary = markerPath + "." + Guid.NewGuid().ToString("N");
                try { File.WriteAllText(temporary, next); File.Move(temporary, markerPath, true); }
                finally { File.Delete(temporary); }
            }
            return true;
        });
    }

    private T WithMarker<T>(Func<T> operation)
    {
        using var mutex = new Mutex(false, mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new TimeoutException("Reconnect profile is busy.");
        }
        catch (AbandonedMutexException) { }
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    public async Task<RouterLogin> LoadAsync(CancellationToken token)
    {
        var id = loadedId = WithMarker(() => ProfileId(File.ReadAllText(markerPath)));
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid reconnect profile identifier.");
        var json = OperatingSystem.IsWindows() ? WindowsCredential.Read(id) : await SecretToolAsync("lookup", id, null, token);
        return JsonSerializer.Deserialize<RouterLogin>(json) ?? throw new InvalidDataException("Invalid reconnect profile.");
    }

    public async Task SaveAsync(RouterLogin login, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        string? old;
        var id = Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(login);
        var temporary = markerPath + "." + id;
        if (OperatingSystem.IsWindows()) WindowsCredential.Write(id, json);
        else await SecretToolAsync("store", id, json, token);
        try
        {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(temporary, id);
            old = WithMarker(() =>
            {
                var previous = Exists ? ProfileId(File.ReadAllText(markerPath)) : null;
                File.Move(temporary, markerPath, true);
                loadedId = id;
                return previous;
            });
        }
        catch
        {
            await DeleteSecretAsync(id);
            throw;
        }
        finally { File.Delete(temporary); }
        if (Guid.TryParseExact(old, "N", out _)) await DeleteSecretAsync(old!);
    }

    internal async Task ForgetProfileAsync()
    {
        if (!Exists) return;
        loadedId = WithMarker(() => ProfileId(File.ReadAllText(markerPath)));
        await ForgetAsync();
    }

    public async Task ForgetAsync()
    {
        var id = loadedId;
        if (id == null) return;
        WithMarker(() =>
        {
            if (Exists && ProfileId(File.ReadAllText(markerPath)) == id)
                File.Delete(markerPath);
            return true;
        });
        if (Guid.TryParseExact(id, "N", out _)) await DeleteSecretAsync(id);
        if (loadedId == id) loadedId = null;
    }

    private static async Task DeleteSecretAsync(string id)
    {
        if (OperatingSystem.IsWindows()) WindowsCredential.Delete(id);
        else await SecretToolAsync("clear", id, null, CancellationToken.None);
    }

    internal static bool IsStorageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or Win32Exception or PlatformNotSupportedException or TimeoutException;

    private static async Task<string> SecretToolAsync(string operation, string id, string? input, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("No system credential store available.");
        var start = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(operation);
        if (operation == "store") start.ArgumentList.Add("--label=Keenetic Manager");
        foreach (var argument in new[] { "application", "keenetic-manager", "profile", id })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot open Secret Service.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token));
            if (process.ExitCode != 0) throw new IOException("Secret Service did not complete the operation.");
            return await output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Secret Service did not respond.");
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private static class WindowsCredential
    {
        private const uint Generic = 1;
        private const uint LocalMachine = 2;
        private const int NotFound = 1168;
        private static string Target(string id) => "KeeneticManager/Resume/" + id;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public uint Flags, Type;
            public string TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint BlobSize;
            public IntPtr Blob;
            public uint Persist, AttributeCount;
            public IntPtr Attributes, Alias, UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWriteW(ref Credential credential, uint flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDeleteW(string target, uint type, uint flags);
        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr buffer);

        internal static void Write(string id, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var credential = new Credential { Type = Generic, TargetName = Target(id), Persist = LocalMachine,
                    BlobSize = (uint)bytes.Length, Blob = pin.AddrOfPinnedObject() };
                if (!CredWriteW(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { CryptographicOperations.ZeroMemory(bytes); pin.Free(); }
        }

        internal static string Read(string id)
        {
            if (!CredReadW(Target(id), Generic, 0, out var pointer)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var credential = Marshal.PtrToStructure<Credential>(pointer);
                return Marshal.PtrToStringUTF8(credential.Blob, checked((int)credential.BlobSize)) ?? "";
            }
            finally { CredFree(pointer); }
        }

        internal static void Delete(string id)
        {
            if (CredDeleteW(Target(id), Generic, 0)) return;
            var error = Marshal.GetLastWin32Error();
            if (error != NotFound) throw new Win32Exception(error);
        }
    }
}
