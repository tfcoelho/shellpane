using System.Runtime.InteropServices;
using System.Text;
using Shellpane.Core.Ssh;

namespace Shellpane.Core.Storage;

/// <summary>Where passwords and key passphrases live. Never the database, never a file, never a log.</summary>
public interface ISecretStore
{
    string? Get(string reference);
    void Set(string secret, string reference, string label);
    void Delete(string reference);
}

/// <summary>
/// Windows Credential Manager (Control Panel › Credential Manager › Windows Credentials), as generic credentials named
/// "Shellpane/&lt;ref&gt;". Each favorite's item is found by its random reference, so renaming a server never orphans it.
/// </summary>
public sealed class CredentialManagerStore : ISecretStore
{
    public CredentialManagerStore(string prefix = "Shellpane/") => Prefix = prefix;

    public string Prefix { get; }

    string Target(string reference) => Prefix + reference;

    public string? Get(string reference)
    {
        if (!CredRead(Target(reference), CRED_TYPE_GENERIC, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_NOT_FOUND) return null;
            throw new System.ComponentModel.Win32Exception(err);
        }
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return "";
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public void Set(string secret, string reference, string label)
    {
        var blob = Encoding.Unicode.GetBytes(secret);
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = Target(reference),
                Comment = label,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
            };
            if (!CredWrite(ref cred, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Array.Clear(blob);
            handle.Free();
        }
    }

    public void Delete(string reference)
    {
        if (!CredDelete(Target(reference), CRED_TYPE_GENERIC, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ERROR_NOT_FOUND) throw new System.ComponentModel.Win32Exception(err);
        }
    }

    const uint CRED_TYPE_GENERIC = 1;
    const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    const int ERROR_NOT_FOUND = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr buffer);
}

/// <summary>For tests, previews, and systems without Credential Manager (secrets last until the app quits).</summary>
public sealed class MemorySecretStore : ISecretStore
{
    readonly Dictionary<string, string> _items = new();

    public string? Get(string reference) { lock (_items) return _items.GetValueOrDefault(reference); }
    public void Set(string secret, string reference, string label) { lock (_items) _items[reference] = secret; }
    public void Delete(string reference) { lock (_items) _items.Remove(reference); }
}

/// <summary>
/// Decides what to tell ssh when it asks for a secret during one connection attempt. The saved secret is offered once;
/// if ssh asks again, it was wrong, so the person is asked instead. A secret the person types is saved only after the
/// connection succeeds.
/// </summary>
public sealed class CredentialContext
{
    public abstract record Decision
    {
        public sealed record Answer(string Secret) : Decision;
        public sealed record AskUser : Decision;
    }

    readonly ISecretStore _store;
    readonly object _lock = new();
    bool _savedOffered;
    string? _typedOnce;
    string? _pendingSave;

    /// <param name="typedSecret">A password typed into the Connect form, used for the first prompt.</param>
    public CredentialContext(string? keychainRef, string label, ISecretStore store, string? typedSecret = null)
    {
        KeychainRef = keychainRef;
        Label = label;
        _store = store;
        _typedOnce = string.IsNullOrEmpty(typedSecret) ? null : typedSecret;
    }

    public string? KeychainRef { get; }
    public string Label { get; }
    public bool SavedSecretWasRejected { get; private set; }

    public Decision Decide(AskpassRequest request)
    {
        if (request.Kind != AskpassKind.Secret) return new Decision.AskUser();
        lock (_lock)
        {
            if (_typedOnce is string typed)
            {
                _typedOnce = null;
                return new Decision.Answer(typed);
            }
            if (!_savedOffered && KeychainRef != null)
            {
                string? saved = null;
                try { saved = _store.Get(KeychainRef); } catch { }
                if (saved != null)
                {
                    _savedOffered = true;
                    return new Decision.Answer(saved);
                }
            }
            if (_savedOffered) SavedSecretWasRejected = true;
            return new Decision.AskUser();
        }
    }

    /// <summary>The person typed this and asked to keep it. Saved by ConnectionSucceeded().</summary>
    public void RememberAfterSuccess(string secret)
    {
        lock (_lock) _pendingSave = secret;
    }

    public void ConnectionSucceeded()
    {
        string? toSave;
        lock (_lock)
        {
            toSave = _pendingSave;
            _pendingSave = null;
        }
        if (toSave != null && KeychainRef != null) _store.Set(toSave, KeychainRef, Label);
    }
}
