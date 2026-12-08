using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public sealed record PowerShellCommandSafetyAnalysis(
    string NormalizedCommand,
    string DecodedInspectionText,
    bool IsDestructive,
    IReadOnlyList<string> DestructiveReasons);

public static partial class HostSafetyBoundaryGuard
{
    private static readonly HashSet<string> ReservedDosDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> ProtectedExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "test-vault.bin",
        "vault.bin",
        "conversations.db",
        "conversations.db-wal",
        "conversations.db-shm",
        "conversations.db.lock",
        "workspace.db",
        "workspace.db-wal",
        "workspace.db-shm",
        "workspace.db.lock",
        "remote_control.db",
        "remote_control.db-wal",
        "remote_control.db-shm",
        "remote_control.db.lock",
        "remote-cert.pfx.dpapi",
        "remote-secrets.dpapi",
        "desktop-session.lock",
        "authorized_keys",
        "logins.json",
        "key4.db",
        "key3.db",
        ".git-credentials",
        ".netrc",
        "_netrc",
        ".npmrc",
        ".pypirc",
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys"
    };

    private static readonly string[] ProtectedPathSubstrings =
    [
        @"\windows\system32\config",
        @"\windows\sysnative\config",
        @"\windows\repair",
        @"\windows\system32\smi",
        @"\boot\bcd",
        @"\efi\microsoft\boot",
        @"\system volume information",
        @"\microsoft\credentials",
        @"\microsoft\vault",
        @"\microsoft\protect",
        @"\microsoft\crypto\rsa\machinekeys",
        @"\microsoft\crypto\keys",
        @"\microsoft\systemcertificates",
        @"\.ssh",
        @"\.gnupg",
        @"\.aws\credentials",
        @"\.aws\sso\cache",
        @"\.azure\accesstokens.json",
        @"\.azure\msal_token_cache",
        @"\.kube\config",
        @"\.config\gcloud",
        @"\.docker\config.json",
        @"\user data\local state",
        @"\1password",
        @"\bitwarden",
        @"\keepass"
    ];

    private static readonly string[] BlockedPowerShellMarkers =
    [
        "cmdkey",
        "vaultcli",
        "credread",
        "credenumerate",
        "protecteddata]::unprotect",
        "protecteddata.unprotect",
        "cryptunprotectdata",
        "unprotect-cmsmessage",
        "sekurlsa",
        "mimikatz",
        "lsass",
        "minidumpwritedump",
        "comsvcs.dll",
        "ntdsutil",
        "vssadmin delete shadows",
        "vssadmin resize shadowstorage",
        "wbadmin delete",
        "bcdedit",
        "format-volume",
        "clear-disk",
        "initialize-disk",
        "cipher /w:"
    ];

    [GeneratedRegex(@"(?:^|[\s;|&()])[-/](?<flag>ec|e(?:n(?:c(?:o(?:d(?:e(?:d(?:c(?:o(?:m(?:m(?:a(?:n(?:d)?)?)?)?)?)?)?)?)?)?)?)?)?)(?:\s*:\s*|\s+)(?:""(?<b64q>[A-Za-z0-9+/=\s]+)""|'(?<b64s>[A-Za-z0-9+/=\s]+)'|(?<b64>[A-Za-z0-9+/=]{8,}))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EncodedCommandFlagRegex();

    [GeneratedRegex(@"FromBase64String\s*\(\s*(?:""(?<b64q>[A-Za-z0-9+/=\s]{8,})""|'(?<b64s>[A-Za-z0-9+/=\s]{8,})')\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FromBase64CallRegex();

    [GeneratedRegex(@"\breg(?:\.exe)?\s+(?:save|export)\s+[^\r\n;|&]*\b(?:hklm|hkey_local_machine)[\\:/]+(?:sam|security|system)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegSaveHiveRegex();

    [GeneratedRegex(@"\b(?:hklm|hkey_local_machine)[\\:/]+(?:sam|security)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectSamSecurityHiveRegex();

    public static string ValidateHostPathOrThrow(string rawPath, string? activeKittexProfileDir = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new WorkspaceValidationException("invalid_argument", "Host path is required.");

        if (rawPath.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Host path contains invalid control characters.");

        string cleaned = WorkspaceStore.StripSurroundingQuotes(rawPath);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new WorkspaceValidationException("invalid_argument", "Host path is required.");

        // Normalize local extended-length prefix \\?\C:\... while blocking \\?\UNC\... and \\.\...
        if (cleaned.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            string rest = cleaned[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ||
                rest.StartsWith("UNC/", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException("blocked_unc_path", "Remote UNC network paths are blocked by host safety boundaries.");
            }

            if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && (rest[2] == '\\' || rest[2] == '/'))
            {
                cleaned = rest;
            }
            else
            {
                throw new WorkspaceValidationException("blocked_protected_path", "Win32 device namespace paths are blocked by host safety boundaries.");
            }
        }
        else if (cleaned.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
                 cleaned.StartsWith("//./", StringComparison.OrdinalIgnoreCase) ||
                 cleaned.StartsWith("//?/", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException("blocked_protected_path", "Win32 device namespace paths are blocked by host safety boundaries.");
        }

        // Reject remote UNC paths immediately before any filesystem/SMB touch
        if (cleaned.StartsWith(@"\\", StringComparison.Ordinal) || cleaned.StartsWith("//", StringComparison.Ordinal))
        {
            throw new WorkspaceValidationException("blocked_unc_path", $"Remote UNC path '{rawPath}' is blocked by host safety boundaries.");
        }

        // Reject NTFS Alternate Data Streams (e.g. C:\dir\file.txt:stream or file.txt:stream)
        bool hasDrivePrefix = cleaned.Length >= 2 && char.IsAsciiLetter(cleaned[0]) && cleaned[1] == ':';
        int colonScanStart = hasDrivePrefix ? 2 : 0;
        if (cleaned.IndexOf(':', colonScanStart) >= 0)
        {
            throw new WorkspaceValidationException(
                "blocked_ads_path",
                $"NTFS Alternate Data Stream path '{rawPath}' is blocked by host safety boundaries.");
        }

        char[] invalidPathChars = Path.GetInvalidPathChars();
        if (cleaned.AsSpan().IndexOfAny(invalidPathChars) >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Host path '{rawPath}' contains invalid path characters.");
        }

        string canonicalPath;
        try
        {
            canonicalPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(cleaned));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid host path '{rawPath}'.", ex);
        }

        // Reject reserved DOS device leaf names (CON, NUL, COM1, etc.)
        string leafName = Path.GetFileName(canonicalPath);
        if (!string.IsNullOrEmpty(leafName))
        {
            int dotIdx = leafName.IndexOf('.');
            string stem = dotIdx >= 0 ? leafName[..dotIdx] : leafName;
            if (ReservedDosDeviceNames.Contains(stem))
            {
                throw new WorkspaceValidationException("blocked_protected_path", $"Reserved device name '{leafName}' is blocked.");
            }
        }

        EnsurePathNotProtectedOrThrow(canonicalPath, activeKittexProfileDir);

        // Walk every existing segment from root to leaf to catch intermediate or leaf junctions/symlinks
        InspectAndValidateReparseChainOrThrow(canonicalPath, activeKittexProfileDir);

        string physicalFinal = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalPath);
        if (!string.IsNullOrWhiteSpace(physicalFinal))
        {
            if (physicalFinal.StartsWith(@"\\", StringComparison.Ordinal) &&
                !physicalFinal.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                throw new WorkspaceValidationException("blocked_unc_path", "Reparse point resolves to a blocked remote UNC path.");
            }

            EnsurePathNotProtectedOrThrow(physicalFinal, activeKittexProfileDir);
        }

        return canonicalPath;
    }

    public static PowerShellCommandSafetyAnalysis ValidatePowerShellCommandOrThrow(
        string commandOrScriptText,
        string? activeKittexProfileDir = null)
    {
        if (string.IsNullOrWhiteSpace(commandOrScriptText))
            throw new WorkspaceValidationException("invalid_argument", "PowerShell command or script text is required.");

        if (commandOrScriptText.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "PowerShell command cannot contain NUL characters.");

        string normalized = commandOrScriptText.Trim();
        var decodedFragments = new List<string> { normalized };
        CollectDecodedPayloadsRecursive(normalized, decodedFragments, depth: 0);

        var combinedSb = new StringBuilder();
        foreach (string frag in decodedFragments)
        {
            if (combinedSb.Length > 0)
                combinedSb.Append('\n');
            combinedSb.Append(frag);
        }

        string fullCorpus = combinedSb.ToString();
        // De-obfuscate PowerShell backtick escapes (e.g. c`m`d`k`e`y -> cmdkey) for security scanning
        string deobfuscated = StripBacktickObfuscation(fullCorpus);
        string collapsedSpaces = CollapseWhitespace(deobfuscated);

        foreach (string marker in BlockedPowerShellMarkers)
        {
            if (deobfuscated.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
                collapsedSpaces.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_command",
                    $"PowerShell command blocked by host safety guard: prohibited credential or system operation '{marker}'.");
            }
        }

        if (RegSaveHiveRegex().IsMatch(deobfuscated) || DirectSamSecurityHiveRegex().IsMatch(deobfuscated))
        {
            throw new WorkspaceValidationException(
                "blocked_protected_command",
                "PowerShell command blocked by host safety guard: access to SAM/SECURITY/SYSTEM registry hives is prohibited.");
        }

        // Scan path-like tokens & expanded environment variable paths inside raw + decoded command corpus
        ScanCommandForProtectedPathsOrThrow(deobfuscated, activeKittexProfileDir);
        if (!string.Equals(fullCorpus, deobfuscated, StringComparison.Ordinal))
        {
            ScanCommandForProtectedPathsOrThrow(fullCorpus, activeKittexProfileDir);
        }

        var destructiveReasons = ClassifyDestructivePowerShellPatterns(deobfuscated);
        return new PowerShellCommandSafetyAnalysis(
            NormalizedCommand: normalized,
            DecodedInspectionText: fullCorpus,
            IsDestructive: destructiveReasons.Count > 0,
            DestructiveReasons: destructiveReasons);
    }

    public static bool IsLexicallyAndPhysicallyInsideRoot(string candidatePath, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath))
            return false;

        string canonicalCandidate;
        string canonicalRoot;
        try
        {
            canonicalCandidate = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(candidatePath.Trim()));
            canonicalRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(rootPath.Trim()));
        }
        catch
        {
            return false;
        }

        if (!ScopedFileExplorer.IsSameOrDescendantPath(canonicalCandidate, canonicalRoot))
            return false;

        string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalRoot);
        string physicalCandidate = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalCandidate);
        if (string.IsNullOrWhiteSpace(physicalRoot) || string.IsNullOrWhiteSpace(physicalCandidate))
            return false;

        if (!ScopedFileExplorer.IsSameOrDescendantPath(physicalCandidate, physicalRoot))
            return false;

        // Also inspect every intermediate and leaf segment under canonicalRoot for escaping reparse targets
        if (!ScopedFileExplorer.PathsEqual(canonicalCandidate, canonicalRoot))
        {
            string rel = Path.GetRelativePath(canonicalRoot, canonicalCandidate);
            string[] segments = rel.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            string current = canonicalRoot;
            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                if (!ScopedFileExplorer.TryGetAttributes(current, out var attrs))
                    continue;
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    continue;

                bool isDir = (attrs & FileAttributes.Directory) != 0;
                foreach (bool finalTarget in new[] { false, true })
                {
                    try
                    {
                        FileSystemInfo? resolved = isDir
                            ? Directory.ResolveLinkTarget(current, returnFinalTarget: finalTarget)
                            : File.ResolveLinkTarget(current, returnFinalTarget: finalTarget);
                        if (resolved is null)
                            return false;

                        string resolvedFull = NormalizeLinkTargetFullPath(current, resolved.FullName);
                        if (!ScopedFileExplorer.IsSameOrDescendantPath(resolvedFull, canonicalRoot) &&
                            !ScopedFileExplorer.IsSameOrDescendantPath(resolvedFull, physicalRoot))
                        {
                            return false;
                        }
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    internal static bool DoesHostGrantCoverPath(
        HostAccessGrantRecord grant,
        string candidateFullPath,
        string? expectedOperationId = null)
    {
        if (grant.Revoked || string.IsNullOrWhiteSpace(candidateFullPath))
            return false;

        if (grant.ScopeKind == HostGrantScopeKind.Once && grant.Decision == WorkGrantDecision.Allow && grant.Consumed)
            return false;

        if (grant.ScopeKind == HostGrantScopeKind.Once &&
            !string.IsNullOrWhiteSpace(grant.OperationId) &&
            !string.IsNullOrWhiteSpace(expectedOperationId) &&
            !string.Equals(grant.OperationId.Trim(), expectedOperationId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        string canonicalTarget;
        try
        {
            canonicalTarget = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(candidateFullPath.Trim()));
        }
        catch
        {
            return false;
        }

        string physicalTarget = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalTarget);

        if (grant.ResolvedHostPath == "*")
            return grant.ScopeKind is HostGrantScopeKind.ElevatedFullAccess or HostGrantScopeKind.Once;

        string grantRoot;
        try
        {
            grantRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(grant.ResolvedHostPath.Trim()));
        }
        catch
        {
            return false;
        }

        string physicalGrantRoot = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(grantRoot);

        if (grant.Decision == WorkGrantDecision.Deny)
        {
            return ScopedFileExplorer.IsSameOrDescendantPath(canonicalTarget, grantRoot) ||
                   ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, grantRoot) ||
                   ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, physicalGrantRoot);
        }

        if (grant.ScopeKind == HostGrantScopeKind.ElevatedFullAccess)
            return true;

        return IsLexicallyAndPhysicallyInsideRoot(canonicalTarget, grantRoot);
    }

    private static void InspectAndValidateReparseChainOrThrow(string canonicalPath, string? activeKittexProfileDir)
    {
        string? root = Path.GetPathRoot(canonicalPath);
        if (string.IsNullOrEmpty(root))
            return;

        string remainder = canonicalPath[root.Length..];
        string[] segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        string current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (!ScopedFileExplorer.TryGetAttributes(current, out var attrs))
                continue;

            if ((attrs & FileAttributes.ReparsePoint) == 0)
                continue;

            bool isDir = (attrs & FileAttributes.Directory) != 0;
            foreach (bool finalTarget in new[] { false, true })
            {
                FileSystemInfo? resolved = null;
                try
                {
                    resolved = isDir
                        ? Directory.ResolveLinkTarget(current, returnFinalTarget: finalTarget)
                        : File.ResolveLinkTarget(current, returnFinalTarget: finalTarget);
                }
                catch
                {
                }

                if (resolved is null)
                    continue;

                string resolvedFull = NormalizeLinkTargetFullPath(current, resolved.FullName);
                if (resolvedFull.StartsWith(@"\\", StringComparison.Ordinal) &&
                    !resolvedFull.StartsWith(@"\\?\", StringComparison.Ordinal))
                {
                    throw new WorkspaceValidationException("blocked_unc_path", "Symbolic link or junction resolves to a remote UNC path.");
                }

                EnsurePathNotProtectedOrThrow(resolvedFull, activeKittexProfileDir);

                // Also validate full remaining path appended onto the resolved junction/symlink target
                string projected = resolvedFull;
                for (int rem = i + 1; rem < segments.Length; rem++)
                {
                    projected = Path.Combine(projected, segments[rem]);
                }

                projected = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(projected));
                EnsurePathNotProtectedOrThrow(projected, activeKittexProfileDir);
            }
        }
    }

    private static string NormalizeLinkTargetFullPath(string linkPath, string rawTarget)
    {
        string t = rawTarget;
        if (t.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            string rest = t[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + rest[4..];
            t = rest;
        }

        if (Path.IsPathRooted(t))
            return ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(t));

        string parent = Path.GetDirectoryName(linkPath) ?? Path.GetPathRoot(linkPath) ?? "";
        return ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(Path.Combine(parent, t)));
    }

    internal static void EnsurePathNotProtectedOrThrow(string fullPath, string? activeKittexProfileDir)
    {
        string normalized = ScopedFileExplorer.TrimTrailingSeparator(fullPath).Replace('/', '\\');
        string fileName = Path.GetFileName(normalized);

        // 1. Active Kittex profile directory (lexical & physical, plus parent host <profileDir> when active store is <profileDir>\remote-control)
        if (!string.IsNullOrWhiteSpace(activeKittexProfileDir))
        {
            string canonicalProfile = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(activeKittexProfileDir.Trim()));
            if (ScopedFileExplorer.IsSameOrDescendantPath(normalized, canonicalProfile))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_path",
                    $"Access to active Kittex profile directory ('{fileName}') is unconditionally blocked.");
            }

            string physicalProfile = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalProfile);
            if (!string.IsNullOrWhiteSpace(physicalProfile) &&
                ScopedFileExplorer.IsSameOrDescendantPath(normalized, physicalProfile))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_path",
                    $"Access to active Kittex profile directory ('{fileName}') is unconditionally blocked.");
            }

            if (TryGetParentHostProfileIfRemoteControl(canonicalProfile, out string parentProfile))
            {
                if (ScopedFileExplorer.IsSameOrDescendantPath(normalized, parentProfile))
                {
                    throw new WorkspaceValidationException(
                        "blocked_protected_path",
                        $"Access to parent Kittex host profile directory ('{fileName}') is unconditionally blocked.");
                }

                string physicalParentProfile = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(parentProfile);
                if (!string.IsNullOrWhiteSpace(physicalParentProfile) &&
                    ScopedFileExplorer.IsSameOrDescendantPath(normalized, physicalParentProfile))
                {
                    throw new WorkspaceValidationException(
                        "blocked_protected_path",
                        $"Access to parent Kittex host profile directory ('{fileName}') is unconditionally blocked.");
                }
            }
        }

        // 2. Default %LocalAppData%\Kittex and %AppData%\Kittex profile directories
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
        {
            string baseAppData = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(baseAppData))
            {
                string defaultKittexRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.Combine(baseAppData, "Kittex"));
                if (ScopedFileExplorer.IsSameOrDescendantPath(normalized, defaultKittexRoot))
                {
                    throw new WorkspaceValidationException(
                        "blocked_protected_path",
                        "Access to Kittex user profile and credential vault directory is unconditionally blocked.");
                }
            }
        }

        // 3. Exact protected vault/DB/key filenames & wildcards
        if (!string.IsNullOrEmpty(fileName))
        {
            if (ProtectedExactFileNames.Contains(fileName) ||
                fileName.StartsWith("conversations.db", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("workspace.db", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("remote_control.db", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".kdbx", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".1pux", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_path",
                    $"Access to protected vault, key, or database file '{fileName}' is unconditionally blocked.");
            }
        }

        // 4. Protected OS, DPAPI, Credential Manager, SSH, GPG, cloud & password-manager directories/files
        string normalizedWithTrailing = normalized + "\\";
        foreach (string sub in ProtectedPathSubstrings)
        {
            string subSlash = sub + "\\";
            if (normalized.EndsWith(sub, StringComparison.OrdinalIgnoreCase) ||
                normalizedWithTrailing.Contains(subSlash, StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(sub, StringComparison.OrdinalIgnoreCase) && IsBoundaryMatch(normalized, sub))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_path",
                    $"Path '{fullPath}' targets a protected OS or credential store ('{sub}') and is unconditionally blocked.");
            }
        }

        // 5. SSH private/public key patterns anywhere under .ssh or id_rsa / id_ed25519 / id_ecdsa / id_dsa
        if (!string.IsNullOrEmpty(fileName) &&
            (fileName.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) ||
             fileName.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase) ||
             fileName.StartsWith("id_ecdsa", StringComparison.OrdinalIgnoreCase) ||
             fileName.StartsWith("id_dsa", StringComparison.OrdinalIgnoreCase)) &&
            normalized.Contains(@"\.ssh\", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "blocked_protected_path",
                $"Access to SSH key '{fileName}' is unconditionally blocked.");
        }

        // 6. Chromium / Edge / Brave User Data credential & cookie databases
        if (normalized.Contains(@"\User Data\", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(fileName))
        {
            if (fileName.StartsWith("Login Data", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Cookies", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Web Data", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "Local State", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_path",
                    $"Access to browser credential/cookie store '{fileName}' is unconditionally blocked.");
            }
        }

        // 7. Firefox profile cookies.sqlite
        if (normalized.Contains(@"\Mozilla\Firefox\Profiles\", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(fileName, "cookies.sqlite", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "blocked_protected_path",
                "Access to Firefox profile credential/cookie store is unconditionally blocked.");
        }
    }

    private static bool TryGetParentHostProfileIfRemoteControl(string canonicalProfile, out string parentProfile)
    {
        parentProfile = "";
        if (string.IsNullOrWhiteSpace(canonicalProfile))
            return false;

        string leaf = Path.GetFileName(canonicalProfile);
        if (!string.Equals(leaf, "remote-control", StringComparison.OrdinalIgnoreCase))
            return false;

        string? rawParent = Path.GetDirectoryName(canonicalProfile);
        if (string.IsNullOrWhiteSpace(rawParent))
            return false;

        string trimmedParent = ScopedFileExplorer.TrimTrailingSeparator(rawParent);
        if (string.IsNullOrWhiteSpace(trimmedParent))
            return false;

        string? pathRoot = Path.GetPathRoot(trimmedParent);
        if (!string.IsNullOrWhiteSpace(pathRoot))
        {
            string trimmedRoot = ScopedFileExplorer.TrimTrailingSeparator(pathRoot);
            if (string.Equals(trimmedParent, pathRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmedParent, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        parentProfile = trimmedParent;
        return true;
    }

    private static bool IsBoundaryMatch(string path, string segmentPattern)
    {
        int idx = path.IndexOf(segmentPattern, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            int end = idx + segmentPattern.Length;
            if (end == path.Length || path[end] == '\\' || path[end] == '/')
                return true;
            idx = path.IndexOf(segmentPattern, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static void CollectDecodedPayloadsRecursive(string text, List<string> sink, int depth)
    {
        if (depth >= 4 || string.IsNullOrWhiteSpace(text))
            return;

        foreach (Match match in EncodedCommandFlagRegex().Matches(text))
        {
            string rawB64 = match.Groups["b64q"].Success
                ? match.Groups["b64q"].Value
                : match.Groups["b64s"].Success
                    ? match.Groups["b64s"].Value
                    : match.Groups["b64"].Value;
            TryAppendDecodedBase64(rawB64, preferUtf16Le: true, sink, depth);
        }

        foreach (Match match in FromBase64CallRegex().Matches(text))
        {
            string rawB64 = match.Groups["b64q"].Success
                ? match.Groups["b64q"].Value
                : match.Groups["b64s"].Value;
            TryAppendDecodedBase64(rawB64, preferUtf16Le: false, sink, depth);
        }
    }

    private static void TryAppendDecodedBase64(string rawBase64, bool preferUtf16Le, List<string> sink, int depth)
    {
        string compact = Regex.Replace(rawBase64 ?? "", @"\s+", "");
        if (compact.Length < 4)
            return;

        try
        {
            byte[] bytes = Convert.FromBase64String(compact);
            if (bytes.Length == 0)
                return;

            string utf16 = Encoding.Unicode.GetString(bytes).Replace("\0", "");
            string utf8 = Encoding.UTF8.GetString(bytes).Replace("\0", "");

            string primary = preferUtf16Le ? utf16 : utf8;
            string secondary = preferUtf16Le ? utf8 : utf16;

            if (!string.IsNullOrWhiteSpace(primary) && !sink.Contains(primary, StringComparer.Ordinal))
            {
                sink.Add(primary);
                CollectDecodedPayloadsRecursive(primary, sink, depth + 1);
            }

            if (!string.IsNullOrWhiteSpace(secondary) &&
                !string.Equals(primary, secondary, StringComparison.Ordinal) &&
                !sink.Contains(secondary, StringComparer.Ordinal))
            {
                sink.Add(secondary);
                CollectDecodedPayloadsRecursive(secondary, sink, depth + 1);
            }
        }
        catch (FormatException)
        {
        }
    }

    private static void ScanCommandForProtectedPathsOrThrow(string commandText, string? activeKittexProfileDir)
    {
        string expanded = ExpandPowerShellAndCmdEnvVars(commandText);

        // Quick substring check for known protected stores & vault filenames directly in expanded text
        foreach (string sub in ProtectedPathSubstrings)
        {
            string fwd = sub.Replace('\\', '/');
            if (expanded.Contains(sub, StringComparison.OrdinalIgnoreCase) ||
                expanded.Contains(fwd, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_command",
                    $"PowerShell command references protected path '{sub}'.");
            }
        }

        foreach (string protectedFile in new[]
                 {
                     "test-vault.bin",
                     "vault.bin",
                     "conversations.db",
                     "workspace.db",
                     "remote_control.db",
                     "remote-cert.pfx.dpapi",
                     "remote-secrets.dpapi",
                     "Login Data",
                     "Local State",
                     "key4.db",
                     "logins.json",
                     ".kdbx"
                 })
        {
            if (expanded.Contains(protectedFile, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_command",
                    $"PowerShell command references protected vault or database '{protectedFile}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(activeKittexProfileDir))
        {
            string normProf = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(activeKittexProfileDir.Trim()));
            string fwdProf = normProf.Replace('\\', '/');
            if (expanded.Contains(normProf, StringComparison.OrdinalIgnoreCase) ||
                expanded.Contains(fwdProf, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_command",
                    "PowerShell command references the active Kittex profile directory.");
            }

            if (TryGetParentHostProfileIfRemoteControl(normProf, out string parentProf))
            {
                string fwdParent = parentProf.Replace('\\', '/');
                if (expanded.Contains(parentProf, StringComparison.OrdinalIgnoreCase) ||
                    expanded.Contains(fwdParent, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "blocked_protected_command",
                        "PowerShell command references the parent Kittex host profile directory.");
                }
            }
        }

        // Extract quoted strings and rooted path tokens to catch junction escapes, ADS, or UNC paths
        foreach (string candidate in ExtractPathCandidatesFromCommand(expanded))
        {
            try
            {
                _ = ValidateHostPathOrThrow(candidate, activeKittexProfileDir);
            }
            catch (WorkspaceValidationException ex) when (
                ex.ErrorCode is "blocked_protected_path" or "blocked_ads_path" or "blocked_unc_path")
            {
                throw new WorkspaceValidationException(
                    "blocked_protected_command",
                    $"PowerShell command references a blocked host path: {ex.Message}",
                    ex);
            }
            catch
            {
            }
        }
    }

    private static List<string> ExtractPathCandidatesFromCommand(string text)
    {
        var list = new List<string>();

        // 1. Single- or double-quoted strings that look like filesystem paths
        for (int i = 0; i < text.Length; i++)
        {
            char q = text[i];
            if (q is not ('"' or '\''))
                continue;

            int end = text.IndexOf(q, i + 1);
            if (end <= i + 1)
                continue;

            string inner = text[(i + 1)..end].Trim();
            if (LooksLikeWindowsOrUncPath(inner))
                list.Add(inner);

            i = end;
        }

        // 2. Unquoted tokens starting with drive letter or UNC
        foreach (string rawTok in text.Split([' ', '\t', '\r', '\n', ';', '|', '(', ')', '{', '}', ',', '=', '"', '\''], StringSplitOptions.RemoveEmptyEntries))
        {
            string tok = rawTok.Trim();
            if (LooksLikeWindowsOrUncPath(tok))
                list.Add(tok);
        }

        // 3. Join-Path <base> <child> combinations (e.g. Join-Path $env:LOCALAPPDATA Kittex)
        foreach (Match jp in Regex.Matches(
            text,
            @"\bJoin-Path\s+(?:-Path\s+)?(?:""(?<p1q>[^""]+)""|'(?<p1s>[^']+)'|(?<p1>[^\s""';|()]+))\s+(?:-ChildPath\s+)?(?:""(?<p2q>[^""]+)""|'(?<p2s>[^']+)'|(?<p2>[^\s""';|()]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            string p1 = jp.Groups["p1q"].Success ? jp.Groups["p1q"].Value : (jp.Groups["p1s"].Success ? jp.Groups["p1s"].Value : jp.Groups["p1"].Value);
            string p2 = jp.Groups["p2q"].Success ? jp.Groups["p2q"].Value : (jp.Groups["p2s"].Success ? jp.Groups["p2s"].Value : jp.Groups["p2"].Value);
            if (LooksLikeWindowsOrUncPath(p1) && !string.IsNullOrWhiteSpace(p2))
            {
                try { list.Add(Path.Combine(p1.Trim(), p2.Trim())); } catch { }
            }
        }

        return list;
    }

    private static bool LooksLikeWindowsOrUncPath(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains("://", StringComparison.Ordinal))
            return false;

        if (candidate.StartsWith(@"\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal))
            return true;

        if (candidate.Length >= 3 &&
            char.IsAsciiLetter(candidate[0]) &&
            candidate[1] == ':' &&
            (candidate[2] == '\\' || candidate[2] == '/'))
        {
            return true;
        }

        return false;
    }

    private static string ExpandPowerShellAndCmdEnvVars(string input)
    {
        string text = Environment.ExpandEnvironmentVariables(input);

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sysDir = Environment.SystemDirectory;

        var knownFallbacks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = localAppData,
            ["APPDATA"] = appData,
            ["USERPROFILE"] = userProfile,
            ["WINDIR"] = winDir,
            ["SYSTEMROOT"] = winDir,
            ["COMSPEC"] = string.IsNullOrEmpty(sysDir) ? "" : Path.Combine(sysDir, "cmd.exe")
        };

        // Expand $($env:VAR), $( ${env:VAR} ), ${env:VAR}, and $env:VAR across all environment variables
        text = Regex.Replace(
            text,
            @"(?:\$\(\s*(?:\$\{env:(?<name>[A-Za-z_][A-Za-z0-9_]*)\}|\$env:(?<name>[A-Za-z_][A-Za-z0-9_]*))\s*\)|\$\{env:(?<name>[A-Za-z_][A-Za-z0-9_]*)\}|\$env:(?<name>[A-Za-z_][A-Za-z0-9_]*))",
            match =>
            {
                string varName = match.Groups["name"].Value;
                string? envVal = Environment.GetEnvironmentVariable(varName);
                if (string.IsNullOrEmpty(envVal) && knownFallbacks.TryGetValue(varName, out string? fb))
                    envVal = fb;
                return !string.IsNullOrEmpty(envVal) ? envVal : match.Value;
            },
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Expand $($HOME), $( ${HOME} ), ${HOME}, and $HOME
        if (!string.IsNullOrEmpty(userProfile))
        {
            text = Regex.Replace(
                text,
                @"(?:\$\(\s*(?:\$\{HOME\}|\$HOME)\s*\)|\$\{HOME\}|\$HOME(?![A-Za-z0-9_]))",
                userProfile,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // Expand [Environment]::GetFolderPath('LocalApplicationData') / GetEnvironmentVariable('LOCALAPPDATA')
        text = Regex.Replace(
            text,
            @"(?:\$\(\s*)?\[(?:System\.)?Environment\]::GetFolderPath\(\s*(?:(?:\[(?:System\.)?Environment\+SpecialFolder\]::)?['""]?(?<sf>[A-Za-z0-9_]+)['""]?)\s*\)(?:\s*\))?",
            match =>
            {
                string sfName = match.Groups["sf"].Value;
                if (Enum.TryParse<Environment.SpecialFolder>(sfName, ignoreCase: true, out var sf))
                {
                    string folderVal = Environment.GetFolderPath(sf);
                    if (!string.IsNullOrEmpty(folderVal))
                        return folderVal;
                }
                return match.Value;
            },
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        text = Regex.Replace(
            text,
            @"(?:\$\(\s*)?\[(?:System\.)?Environment\]::GetEnvironmentVariable\(\s*['""](?<ev>[A-Za-z_][A-Za-z0-9_]*)['""](?:\s*,\s*[^)]+)?\s*\)(?:\s*\))?",
            match =>
            {
                string evName = match.Groups["ev"].Value;
                string? val = Environment.GetEnvironmentVariable(evName);
                if (string.IsNullOrEmpty(val) && knownFallbacks.TryGetValue(evName, out string? fb))
                    val = fb;
                return !string.IsNullOrEmpty(val) ? val : match.Value;
            },
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Unwrap any remaining $(C:\...) path subexpression wrappers so path extraction sees full joined path
        text = Regex.Replace(
            text,
            @"\$\(\s*(?<p>(?:[A-Za-z]:[\\/]|\\\\)[^()""']*?)\s*\)",
            "${p}",
            RegexOptions.CultureInvariant);

        if (!string.IsNullOrEmpty(userProfile))
        {
            text = Regex.Replace(text, @"(?<=^|[\s""'=])~(?=[\\/])", userProfile);
        }

        return text;
    }

    private static List<string> ClassifyDestructivePowerShellPatterns(string text)
    {
        var reasons = new List<string>();

        if (Regex.IsMatch(text, @"\b(?:Remove-Item|ri|rm|rmdir|del|erase|rd)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            if (Regex.IsMatch(text, @"(?:-Recurse|-Force|/s\b|/q\b|\bHKLM:|\bHKCU:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                reasons.Add("Recursive, forced, or registry deletion via Remove-Item / del.");
            else
                reasons.Add("Deletes filesystem or provider items via Remove-Item.");
        }

        if (Regex.IsMatch(text, @"\b(?:Clear-Content|Clear-Item)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            reasons.Add("Truncates or clears existing item contents.");

        if (Regex.IsMatch(text, @"\b(?:Stop-Computer|Restart-Computer)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            reasons.Add("Shuts down or restarts the host computer.");

        if (Regex.IsMatch(text, @"\b(?:Remove-Service|sc(?:\.exe)?\s+delete)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            reasons.Add("Deletes a Windows service.");

        if (Regex.IsMatch(text, @"\breg(?:\.exe)?\s+delete\b|\bRemove-ItemProperty\s+[^\r\n]*\bHKLM:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            reasons.Add("Deletes Windows registry keys or values.");

        if (Regex.IsMatch(text, @"\b(?:Stop-Process\b[^\r\n]*-Force|taskkill(?:\.exe)?\b[^\r\n]*/f)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            reasons.Add("Force-terminates host processes.");

        return reasons;
    }

    private static string StripBacktickObfuscation(string text)
    {
        if (text.IndexOf('`') < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '`' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                // Preserve `n, `r, `t newline/tab escapes as whitespace; strip obfuscation backticks on letters/symbols
                if (next is 'n' or 'r' or 't')
                {
                    sb.Append(' ');
                    i++;
                    continue;
                }

                continue;
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static string CollapseWhitespace(string text) =>
        Regex.Replace(text, @"\s+", " ").Trim();
}

// ==================== Win32 Job Object Containment ====================

public static class HostProcessContainment
{
    public const long DefaultHostProcessMaxMemoryBytes = 512L * 1024 * 1024;

    public static IntPtr TryAssignKillOnCloseJob(Process process, long? maxMemoryBytes = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        return WindowsHostJobNative.TryAssignJob(process, maxMemoryBytes);
    }

    public static void CloseJobHandle(IntPtr jobHandle)
    {
        if (OperatingSystem.IsWindows() && jobHandle != IntPtr.Zero)
        {
            WindowsHostJobNative.CloseJob(jobHandle);
        }
    }

    public static void KillProcessTreeBestEffort(Process? process, IntPtr jobHandle = default)
    {
        if (OperatingSystem.IsWindows() && jobHandle != IntPtr.Zero)
        {
            WindowsHostJobNative.CloseJob(jobHandle);
        }

        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
        catch
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsHostJobNative
    {
        private const uint JobObjectLimitProcessMemory = 0x00000100;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformationClass = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob,
            int infoType,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static IntPtr TryAssignJob(Process process, long? maxMemoryBytes)
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                uint flags = JobObjectLimitKillOnJobClose;
                nuint memLimit = 0;
                if (maxMemoryBytes is > 0)
                {
                    flags |= JobObjectLimitProcessMemory;
                    memLimit = (nuint)Math.Max(64L * 1024 * 1024, maxMemoryBytes.Value);
                }

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = flags
                    },
                    ProcessMemoryLimit = memLimit
                };

                if (!SetInformationJobObject(
                        job,
                        JobObjectExtendedLimitInformationClass,
                        ref info,
                        (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()) ||
                    !AssignProcessToJobObject(job, process.Handle))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }

                return job;
            }
            catch
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }

        public static void CloseJob(IntPtr jobHandle)
        {
            if (jobHandle != IntPtr.Zero)
            {
                try { _ = CloseHandle(jobHandle); } catch { }
            }
        }
    }
}
