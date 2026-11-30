using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Finance.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Finance.App;

// A single non-roaming, current-user credential. The origin and account cannot be
// updated independently of the cookie. No session material is written to app files.
[SupportedOSPlatform("windows")]
internal sealed class WindowsSessionVault(string target = "EveryoneSoftware.Finance/RememberedSession/v1",
    string intentPath = @"Software\EveryoneSoftware\Finance\SignOutIntent\v1")
{
    private const int NotFound = 1168;
    private const uint Generic = 1, PersistLocalMachine = 2, MaxBlobBytes = 2560;

    public RememberedSession? Load() => Locked(Read);

    public bool Save(RememberedSession session) => Locked(() =>
    {
        if (IsMarked(session)) return false;
        Write(session);
        return true;
    });

    // An in-flight renewal must not resurrect a removed session or overwrite another account.
    public bool Replace(RememberedSession expected, RememberedSession replacement) => Locked(() =>
    {
        if (!SameSession(expected, replacement) || IsMarked(expected) || Read() != expected) return false;
        if (replacement != expected) Write(replacement);
        return true;
    });

    public bool RemoveMatching(RememberedSession expected) => Locked(() =>
    {
        var current = Read();
        if (current == expected) Delete();
        else if (current is not null && SameSession(current, expected)) return false;
        return true;
    });

    internal static bool SameSession(RememberedSession left, RememberedSession right) =>
        left.Origin == right.Origin && left.AccountId == right.AccountId && left.SessionId == right.SessionId;

    public bool IsSignedOut(RememberedSession session) => Locked(() => IsMarked(session));

    // Retain the current-user tombstone after deletion so stale writers cannot revive this session.
    public void MarkSignedOut(RememberedSession session) => Locked(() =>
    {
        using var key = Registry.CurrentUser.CreateSubKey(intentPath);
        key.SetValue(IntentName(session), 1, RegistryValueKind.DWord);
        var status = RegFlushKey(key.Handle);
        if (status != 0) throw new Win32Exception(status);
        return true;
    });

    private bool IsMarked(RememberedSession session)
    {
        using var key = Registry.CurrentUser.OpenSubKey(intentPath);
        return key?.GetValue(IntentName(session)) is not null;
    }

    // The cookie is deliberately excluded: renewal cannot sidestep a sign-out intent.
    private static string IntentName(RememberedSession session) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { session.Origin, session.AccountId, session.SessionId })));

    private T Locked<T>(Func<T> action)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var gate = new Mutex(false, $@"Global\EveryoneSoftware.Finance.Session.{user.User!.Value}");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Finance credential storage is busy.");
        }
        catch (AbandonedMutexException) { /* Ownership transferred; each vault operation is atomic. */ }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    private RememberedSession? Read()
    {
        if (!CredRead(target, Generic, 0, out var pointer))
        {
            if (Marshal.GetLastPInvokeError() == NotFound) return null;
            throw new Win32Exception();
        }
        RememberedSession? session = null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.BlobSize is > 0 and <= MaxBlobBytes && credential.Blob != IntPtr.Zero)
            {
                var bytes = new byte[credential.BlobSize];
                try
                {
                    Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                    session = JsonSerializer.Deserialize<RememberedSession>(bytes);
                }
                catch (JsonException) { /* Unrecognized records aren't a sign-out target. */ }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        finally { CredFree(pointer); }
        if (session?.Origin is { Length: > 0 })
        {
            try
            {
                if (FinanceClient.ParseOrigin(session.Origin).AbsoluteUri == session.Origin) return session;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    private void Write(RememberedSession session)
    {
        if (!session.IsUsable || FinanceClient.ParseOrigin(session.Origin).Scheme != Uri.UriSchemeHttps)
            throw new IOException("Finance could not save this session.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(session, SessionJson);
        try
        {
            if (bytes.Length > MaxBlobBytes) throw new IOException("Finance could not save this session.");
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var credential = new Credential
                {
                    Type = Generic, Target = target, Persist = PersistLocalMachine,
                    BlobSize = (uint)bytes.Length, Blob = pin.AddrOfPinnedObject()
                };
                if (!CredWrite(ref credential, 0)) throw new Win32Exception();
            }
            finally { pin.Free(); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static readonly JsonSerializerOptions SessionJson = new() { IgnoreReadOnlyProperties = true };

    private void Delete()
    {
        if (!CredDelete(target, Generic, 0) && Marshal.GetLastPInvokeError() != NotFound)
            throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string? Target, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string name, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string name, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegFlushKey(SafeRegistryHandle key);
}
