using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace Kittex.Desktop;

internal static class WindowsCredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistOnThisMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxBlobSize = 5 * 512;
    private static readonly string OpenAiTarget = GetOpenAiTarget();

    public static bool HasOpenAiKey() => Read(OpenAiTarget, loadSecret: false).Exists;

    public static string? ReadOpenAiKey() => Read(OpenAiTarget, loadSecret: true).Key;

    public static void SaveOpenAiKey(string key) => Save(OpenAiTarget, key);

    public static void RemoveOpenAiKey() => Remove(OpenAiTarget);

    private static string GetOpenAiTarget()
    {
        if (Environment.GetEnvironmentVariable("KITTEX_PROFILE_DIR") is not { Length: > 0 } directory)
            return "Kittex/OpenAI/ApiKey";

        string profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile)));
        return $"Kittex/Profile/{hash}/OpenAI/ApiKey";
    }

    private static (bool Exists, string? Key) Read(string target, bool loadSecret)
    {
        if (!CredRead(target, GenericCredential, 0, out nint pointer))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound)
                return (false, null);

            throw new InvalidOperationException($"Windows Credential Manager could not read the OpenAI key (error {error}).");
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.Blob == 0 || credential.BlobSize == 0 ||
                credential.BlobSize > MaxBlobSize || credential.BlobSize % sizeof(char) != 0)
            {
                throw new InvalidOperationException("The OpenAI key saved in Windows Credential Manager has an invalid format.");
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
            throw new ArgumentException("Enter an OpenAI API key without spaces or line breaks.", nameof(key));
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
                    throw new InvalidOperationException($"Windows Credential Manager could not save the OpenAI key (error {error}).");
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
                throw new InvalidOperationException($"Windows Credential Manager could not remove the OpenAI key (error {error}).");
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
