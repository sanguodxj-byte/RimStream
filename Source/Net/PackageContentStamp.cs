using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RimStream.Net;

internal sealed record PackageSource(string PackageId, string Name, string Root, string[] LoadFolders, Guid[] LoadedModules);

internal static class PackageContentStamp
{
    internal static ModEntry Measure(PackageSource package, CancellationToken cancel)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(package.Root));
        if (Path.GetPathRoot(root) == root || string.IsNullOrWhiteSpace(package.Root))
            throw new InvalidDataException("Missing package load root.");

        var inPackageRelatives = new List<string>(package.LoadFolders.Length);
        foreach (string folder in package.LoadFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            string relative = Path.GetRelativePath(root, fullFolder).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                continue;
            inPackageRelatives.Add(relative);
        }
        // All conditional LoadFolders may be inactive. Zero entries differ from an explicit root.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("RimStream:package:1"u8);
        AppendCount(hash, inPackageRelatives.Count);
        foreach (string relative in inPackageRelatives)
            AppendText(hash, relative);
        AppendCount(hash, package.LoadedModules.Length);
        foreach (Guid module in package.LoadedModules)
            hash.AppendData(module.ToByteArray());

        // Hash the installed package, including packed assets and opaque mod resources.
        // Paths are relative; installation location, timestamps and directory order are not identity.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try { Visit(root); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return new ModEntry(package.PackageId, TruncateUtf8(package.Name, ModManifest.MaxStringBytes),
            Convert.ToHexString(hash.GetHashAndReset()));

        void Visit(string directory)
        {
            cancel.ThrowIfCancellationRequested();
            var entries = new DirectoryInfo(directory).GetFileSystemInfos();
            Array.Sort(entries, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            foreach (var entry in entries)
            {
                cancel.ThrowIfCancellationRequested();
                if (entry.Name is ".git" or ".hg" or ".svn") continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot verify a linked package entry.");
                if (entry is DirectoryInfo)
                {
                    Visit(entry.FullName);
                    continue;
                }

                AppendText(hash, Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'));
                using var file = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite, 1, FileOptions.SequentialScan);
                long length = file.Length;
                AppendCount(hash, length);
                int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    hash.AppendData(buffer.AsSpan(0, read));
                }
                if (file.Position != length || file.Length != length)
                    throw new IOException("Package file changed during verification.");
            }
        }
    }

    private static void AppendText(IncrementalHash hash, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        AppendCount(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void AppendCount(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    internal static ModEntry MeasureFast(PackageSource package)
    {
        string root = string.IsNullOrWhiteSpace(package.Root)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(package.Root));

        var inPackageRelatives = new List<string>(package.LoadFolders.Length);
        foreach (string folder in package.LoadFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root))
            {
                inPackageRelatives.Add(fullFolder.Replace('\\', '/'));
                continue;
            }
            string relative = Path.GetRelativePath(root, fullFolder).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                continue;
            inPackageRelatives.Add(relative);
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("RimStream:fast:1"u8);
        AppendText(hash, (package.PackageId ?? string.Empty).Trim().ToLowerInvariant());
        AppendCount(hash, inPackageRelatives.Count);
        foreach (string relative in inPackageRelatives)
            AppendText(hash, relative);
        AppendCount(hash, package.LoadedModules.Length);
        foreach (Guid module in package.LoadedModules)
            hash.AppendData(module.ToByteArray());

        string pkgId = TruncateUtf8((package.PackageId ?? string.Empty).Trim(), ModManifest.MaxStringBytes);
        string name = TruncateUtf8((package.Name ?? string.Empty).Trim(), ModManifest.MaxStringBytes);
        return new ModEntry(pkgId, name, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static string TruncateUtf8(string? value, int maxBytes)
    {
        string text = value ?? string.Empty;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length <= maxBytes) return text;
        int len = maxBytes;
        while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
        if (len > 0 && (utf8[len - 1] & 0x80) != 0) len--;
        return Encoding.UTF8.GetString(utf8, 0, len);
    }
}
