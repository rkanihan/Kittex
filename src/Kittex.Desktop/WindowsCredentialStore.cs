using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal interface ICredentialStore
{
    bool HasKey(string connectionId);
    string? ReadKey(string connectionId);
    void SaveKey(string connectionId, string key);
    void RemoveKey(string connectionId);
}

internal sealed class WindowsCredentialManagerStore : ICredentialStore
{
    public static readonly WindowsCredentialManagerStore Instance = new();

    public bool HasKey(string connectionId) => WindowsCredentialStore.HasKey(connectionId);

    public string? ReadKey(string connectionId) => WindowsCredentialStore.ReadKey(connectionId);

    public void SaveKey(string connectionId, string key) => WindowsCredentialStore.SaveKey(connectionId, key);

    public void RemoveKey(string connectionId) => WindowsCredentialStore.RemoveKey(connectionId);
}

internal sealed class DpapiIsolatedCredentialStore : ICredentialStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const int MaxKeyLength = 5 * 512 / sizeof(char);
    private readonly object _gate = new();
    private readonly string _vaultPath;

    public DpapiIsolatedCredentialStore(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        string fullDir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(fullDir);
        _vaultPath = Path.Combine(fullDir, "test-vault.bin");
    }

    public string VaultPath => _vaultPath;

    public bool HasKey(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        lock (_gate)
        {
            var entries = LoadEntriesLocked();
            return entries.TryGetValue(connectionId, out var value) && !string.IsNullOrEmpty(value);
        }
    }

    public string? ReadKey(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        lock (_gate)
        {
            var entries = LoadEntriesLocked();
            return entries.TryGetValue(connectionId, out var value) && !string.IsNullOrEmpty(value) ? value : null;
        }
    }

    public void SaveKey(string connectionId, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength ||
            key.Any(character => character is < '!' or > '~'))
        {
            throw new ArgumentException("Enter an API key without spaces or line breaks.", nameof(key));
        }

        lock (_gate)
        {
            var entries = LoadEntriesLocked();
            entries[connectionId] = key;
            SaveEntriesLocked(entries);
        }
    }

    public void RemoveKey(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        lock (_gate)
        {
            if (!File.Exists(_vaultPath))
                return;

            var entries = LoadEntriesLocked();
            if (entries.Remove(connectionId))
                SaveEntriesLocked(entries);
        }
    }

    private Dictionary<string, string> LoadEntriesLocked()
    {
        if (!File.Exists(_vaultPath))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        byte[] encrypted = File.ReadAllBytes(_vaultPath);
        if (encrypted.Length == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        byte[] decrypted = Unprotect(encrypted);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(decrypted);
            return parsed is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decrypted);
        }
    }

    private void SaveEntriesLocked(Dictionary<string, string> entries)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(entries);
        byte[] encrypted;
        try
        {
            encrypted = Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        string directory = Path.GetDirectoryName(_vaultPath)!;
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(directory, $"test-vault.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(staging, encrypted);
            File.Move(staging, _vaultPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
            catch (IOException)
            {
            }
        }
    }

    private static byte[] Protect(byte[] plaintext)
    {
        int length = Math.Max(1, plaintext.Length);
        nint inPtr = Marshal.AllocHGlobal(length);
        try
        {
            if (plaintext.Length > 0)
                Marshal.Copy(plaintext, 0, inPtr, plaintext.Length);
            else
                Marshal.WriteByte(inPtr, 0);

            var inBlob = new DataBlob
            {
                cbData = (uint)plaintext.Length,
                pbData = inPtr
            };

            if (!CryptProtectData(
                    ref inBlob,
                    "KittexIsolatedCredentialVault",
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outBlob))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"Windows DPAPI could not encrypt the isolated vault (error {error}).");
            }

            try
            {
                byte[] cipher = new byte[outBlob.cbData];
                if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
                    Marshal.Copy(outBlob.pbData, cipher, 0, (int)outBlob.cbData);
                return cipher;
            }
            finally
            {
                if (outBlob.pbData != nint.Zero)
                    _ = LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            byte[] zeros = new byte[length];
            Marshal.Copy(zeros, 0, inPtr, length);
            Marshal.FreeHGlobal(inPtr);
        }
    }

    private static byte[] Unprotect(byte[] ciphertext)
    {
        int length = Math.Max(1, ciphertext.Length);
        nint inPtr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.Copy(ciphertext, 0, inPtr, ciphertext.Length);
            var inBlob = new DataBlob
            {
                cbData = (uint)ciphertext.Length,
                pbData = inPtr
            };

            if (!CryptUnprotectData(
                    ref inBlob,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outBlob))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"Windows DPAPI could not decrypt the isolated vault (error {error}).");
            }

            try
            {
                byte[] plain = new byte[outBlob.cbData];
                if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
                    Marshal.Copy(outBlob.pbData, plain, 0, (int)outBlob.cbData);
                return plain;
            }
            finally
            {
                if (outBlob.pbData != nint.Zero)
                {
                    if (outBlob.cbData > 0)
                    {
                        byte[] zeros = new byte[outBlob.cbData];
                        Marshal.Copy(zeros, 0, outBlob.pbData, (int)outBlob.cbData);
                    }

                    _ = LocalFree(outBlob.pbData);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public nint pbData;
    }

    [DllImport("Crypt32.dll", EntryPoint = "CryptProtectData", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("Crypt32.dll", EntryPoint = "CryptUnprotectData", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("Kernel32.dll", EntryPoint = "LocalFree", ExactSpelling = true, SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}

internal static class WindowsCredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistOnThisMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxBlobSize = 5 * 512;
    private static readonly string TargetPrefix = GetTargetPrefix();

    public static bool HasKey(string connectionId) => Read(GetTarget(connectionId), loadSecret: false).Exists;

    public static string? ReadKey(string connectionId) => Read(GetTarget(connectionId), loadSecret: true).Key;

    public static void SaveKey(string connectionId, string key) => Save(GetTarget(connectionId), key);

    public static void RemoveKey(string connectionId) => Remove(GetTarget(connectionId));

    private static string GetTarget(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        if (connectionId == ChatStore.LegacyOpenAiConnectionId)
            return $"{TargetPrefix}/OpenAI/ApiKey";

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connectionId)));
        return $"{TargetPrefix}/Connections/{hash}/ApiKey";
    }

    private static string GetTargetPrefix()
    {
        if (Environment.GetEnvironmentVariable("KITTEX_PROFILE_DIR") is not { Length: > 0 } directory)
            return "Kittex";

        string profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile)));
        return $"Kittex/Profile/{hash}";
    }

    private static (bool Exists, string? Key) Read(string target, bool loadSecret)
    {
        if (!CredRead(target, GenericCredential, 0, out nint pointer))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound)
                return (false, null);

            throw new InvalidOperationException($"Windows Credential Manager could not read the API key (error {error}).");
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.Blob == 0 || credential.BlobSize == 0 ||
                credential.BlobSize > MaxBlobSize || credential.BlobSize % sizeof(char) != 0)
            {
                throw new InvalidOperationException("The API key saved in Windows Credential Manager has an invalid format.");
            }

            string? key = loadSecret ? Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / sizeof(char)) : null;
            return (true, key);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    private static void Save(string target, string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxBlobSize / sizeof(char) ||
            key.Any(character => character is < '!' or > '~'))
        {
            throw new ArgumentException("Enter an API key without spaces or line breaks.", nameof(key));
        }

        nint targetPointer = Marshal.StringToCoTaskMemUni(target);
        try
        {
            nint keyPointer = Marshal.StringToCoTaskMemUni(key);
            try
            {
                var credential = new Credential
                {
                    Type = GenericCredential,
                    TargetName = targetPointer,
                    BlobSize = (uint)(key.Length * sizeof(char)),
                    Blob = keyPointer,
                    Persist = PersistOnThisMachine
                };

                if (!CredWrite(ref credential, 0))
                {
                    int error = Marshal.GetLastPInvokeError();
                    throw new InvalidOperationException($"Windows Credential Manager could not save the API key (error {error}).");
                }
            }
            finally
            {
                Marshal.ZeroFreeCoTaskMemUnicode(keyPointer);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(targetPointer);
        }
    }

    private static void Remove(string target)
    {
        if (!CredDelete(target, GenericCredential, 0))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != ErrorNotFound)
                throw new InvalidOperationException($"Windows Credential Manager could not remove the API key (error {error}).");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [DllImport("Advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("Advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint credential);
}
