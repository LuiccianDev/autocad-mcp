using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Manages per-process Gateway instance files in <see cref="GatewayProtocol.InstanceDirectory"/>
/// for automatic port and session-token discovery without manual configuration.
/// </summary>
public static class InstanceDiscovery
{
    /// <summary>Maximum allowed size in bytes for a discovery descriptor JSON file.</summary>
    public const long MaxDescriptorBytes = 16 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode OwnerOnlyFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static bool IsReparsePoint(FileSystemInfo info) =>
        info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsPathReparsePoint(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            // Path may not exist or may be a broken symlink; fall through to ResolveLinkTarget.
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: false) is not null;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool HasReparsePointInPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(fullPath);
        string current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            if (IsPathReparsePoint(current))
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity BuildOwnerOnlyDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return security;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity BuildOwnerOnlyFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        return security;
    }

    private static FileStream CreateSecureTempFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileInfo(path).Create(
                FileMode.CreateNew,
                FileSystemRights.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None,
                BuildOwnerOnlyFileSecurity());
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = OwnerOnlyFileMode,
        };
        return new FileStream(path, options);
    }

    private static DirectoryInfo EnsureSecureDirectory(string dir)
    {
        if (HasReparsePointInPath(dir))
        {
            throw new IOException($"Instance discovery directory '{dir}' or an ancestor cannot be a symbolic link or junction.");
        }

        DirectoryInfo dirInfo;
        if (OperatingSystem.IsWindows())
        {
            DirectorySecurity security = BuildOwnerOnlyDirectorySecurity();
            dirInfo = Directory.Exists(dir)
                ? new DirectoryInfo(dir)
                : FileSystemAclExtensions.CreateDirectory(security, dir);

            if (IsReparsePoint(dirInfo))
            {
                throw new IOException($"Instance discovery directory '{dir}' cannot be a symbolic link or junction.");
            }

            FileSystemAclExtensions.SetAccessControl(dirInfo, security);
        }
        else
        {
            dirInfo = Directory.CreateDirectory(dir, OwnerOnlyDirectoryMode);
            if (IsReparsePoint(dirInfo))
            {
                throw new IOException($"Instance discovery directory '{dir}' cannot be a symbolic link or junction.");
            }

            File.SetUnixFileMode(dir, OwnerOnlyDirectoryMode);
        }

        return dirInfo;
    }

    /// <summary>Returns the instance descriptor file path for a given process id.</summary>
    public static string GetInstanceFilePath(int pid, string? directory = null)
    {
        string dir = ResolveDir(directory);
        return Path.Combine(dir, $"{pid}.json");
    }

    /// <summary>
    /// Atomically publishes the instance descriptor and prunes descriptors belonging to exited processes.
    /// </summary>
    public static string Publish(
        InstanceDescriptor descriptor,
        string? directory = null,
        Func<int, bool>? isProcessAlive = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Pid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "PID must be positive.");
        }

        if (descriptor.Port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "Port must be between 1 and 65535.");
        }

        string dir = ResolveDir(directory);
        EnsureSecureDirectory(dir);

        PruneDeadInstances(dir, descriptor.Pid, isProcessAlive);

        string target = Path.Combine(dir, $"{descriptor.Pid}.json");
        string temp = Path.Combine(dir, $".{descriptor.Pid}.{Guid.NewGuid():N}.tmp");
        byte[] payload = Utf8NoBom.GetBytes(JsonSerializer.Serialize(descriptor, JsonOptions));

        try
        {
            using (FileStream fs = CreateSecureTempFile(temp))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush();
            }

            // On Windows, File.Move(..., overwrite: true) is not atomic against a concurrent
            // reparse-point swap of target; owner-only directory ACLs prevent untrusted local
            // modification while this check rejects any pre-existing reparse point at target.
            if (IsPathReparsePoint(target))
            {
                throw new IOException($"Instance descriptor target '{target}' cannot be a symbolic link or reparse point.");
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp) && !IsPathReparsePoint(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // Best-effort cleanup of temp file
            }
        }

        return target;
    }

    /// <summary>Deletes the descriptor file for the given PID if present.</summary>
    public static void Remove(int pid, string? directory = null)
    {
        try
        {
            string dir = ResolveDir(directory);
            if (HasReparsePointInPath(dir))
            {
                return;
            }

            string path = Path.Combine(dir, $"{pid}.json");
            if (IsPathReparsePoint(path))
            {
                return;
            }

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors on shutdown
        }
    }

    /// <summary>
    /// Removes stale descriptor files whose PID no longer corresponds to a live process.
    /// </summary>
    public static int PruneDeadInstances(
        string? directory = null,
        int? keepPid = null,
        Func<int, bool>? isProcessAlive = null)
    {
        string dir = ResolveDir(directory);
        var dirInfo = new DirectoryInfo(dir);
        if (!dirInfo.Exists || HasReparsePointInPath(dir))
        {
            return 0;
        }

        Func<int, bool> probe = isProcessAlive ?? DefaultIsProcessAlive;
        int removed = 0;

        foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!TryParsePidStem(stem, out int pid))
            {
                continue;
            }

            if (keepPid.HasValue && pid == keepPid.Value)
            {
                continue;
            }

            if (!probe(pid))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && !IsReparsePoint(fi))
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
                catch (IOException)
                {
                    // Ignore locked or already deleted files
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore transient permissions race during cleanup
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Returns the newest live Gateway instance descriptor, or null if none exist.
    /// </summary>
    public static InstanceDescriptor? FindNewestLive(
        string? directory = null,
        Func<int, bool>? isProcessAlive = null)
    {
        var live = EnumerateLiveDescriptors(directory, isProcessAlive);
        return live.Count == 0 ? null : live[0];
    }

    /// <summary>
    /// Returns the newest live Gateway instance bound to <paramref name="port"/>, or null if none match.
    /// </summary>
    public static InstanceDescriptor? FindLiveByPort(
        int port,
        string? directory = null,
        Func<int, bool>? isProcessAlive = null)
    {
        var live = EnumerateLiveDescriptors(directory, isProcessAlive);
        return live.FirstOrDefault(d => d.Port == port);
    }

    internal static bool TryReadBoundedUtf8(Stream stream, int maxBytes, out string content)
    {
        content = string.Empty;
        byte[] buffer = new byte[maxBytes + 1];
        int totalRead = 0;

        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead > maxBytes)
        {
            return false;
        }

        int offset = 0;
        if (totalRead >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            offset = 3;
        }

        content = Utf8NoBom.GetString(buffer, offset, totalRead - offset);
        return true;
    }

    private static bool TryReadBoundedUtf8(string path, int maxBytes, out string content)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
        };
        using var fs = new FileStream(path, options);
        return TryReadBoundedUtf8(fs, maxBytes, out content);
    }

    private static List<InstanceDescriptor> EnumerateLiveDescriptors(
        string? directory,
        Func<int, bool>? isProcessAlive)
    {
        string dir = ResolveDir(directory);
        var dirInfo = new DirectoryInfo(dir);
        if (!dirInfo.Exists || HasReparsePointInPath(dir))
        {
            return [];
        }

        Func<int, bool> probe = isProcessAlive ?? DefaultIsProcessAlive;
        var candidates = new List<(DateTime Timestamp, InstanceDescriptor Descriptor)>();

        foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!TryParsePidStem(stem, out int pid) || !probe(pid))
            {
                continue;
            }

            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || IsReparsePoint(fi) || fi.Length > MaxDescriptorBytes)
                {
                    continue;
                }

                if (!TryReadBoundedUtf8(file, (int)MaxDescriptorBytes, out string raw))
                {
                    continue;
                }

                var desc = JsonSerializer.Deserialize<InstanceDescriptor>(raw);
                if (desc == null || desc.Pid != pid || desc.Port is <= 0 or > 65535 || !GatewayProtocol.IsValidToken(desc.Token))
                {
                    continue;
                }

                bool hasStartedUtc = DateTime.TryParse(
                    desc.StartedUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out DateTime parsedStarted);

                if (isProcessAlive is null && hasStartedUtc && IsStaleReusedPid(pid, parsedStarted))
                {
                    continue;
                }

                DateTime stamp = hasStartedUtc ? parsedStarted : File.GetLastWriteTimeUtc(file);
                candidates.Add((stamp, desc));
            }
            catch
            {
                // Skip unreadable or malformed descriptor files
            }
        }

        return candidates.OrderByDescending(c => c.Timestamp).Select(c => c.Descriptor).ToList();
    }

    private static bool TryParsePidStem(string stem, out int pid)
    {
        pid = 0;
        if (string.IsNullOrEmpty(stem))
        {
            return false;
        }

        foreach (char ch in stem)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
    }

    private static string ResolveDir(string? directory) =>
        string.IsNullOrWhiteSpace(directory) ? GatewayProtocol.InstanceDirectory : directory;

    private static bool IsStaleReusedPid(int pid, DateTime descriptorStartedUtc)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            DateTime procStartUtc = proc.StartTime.ToUniversalTime();
            // A process started more than 5 seconds AFTER the descriptor was written cannot own that descriptor.
            return procStartUtc > descriptorStartedUtc.AddSeconds(5);
        }
        catch
        {
            return false;
        }
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }
}
