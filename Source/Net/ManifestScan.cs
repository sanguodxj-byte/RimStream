using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Verse;

namespace RimStream.Net;

internal sealed class ManifestScan : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    internal Task<ModManifest> Result { get; }

    internal ManifestScan()
    {
        if (!UnityData.IsInMainThread || !PlayDataLoader.Loaded)
            throw new InvalidOperationException("Play data must be loaded before verifying packages.");

        string version = RimWorld.VersionControl.CurrentVersionStringWithRev;
        string defsHash = CaptureLocalDefsHash();
        var inputs = LoadedModManager.RunningModsListForReading.Select(mod =>
            new PackageSource(mod.PackageId, mod.Name, mod.RootDir,
                mod.foldersToLoadDescendingOrder.ToArray(),
                mod.assemblies.loadedAssemblies.Select(asm => asm.ManifestModule.ModuleVersionId).ToArray())).ToArray();
        CancellationToken token = _cancel.Token;
        Result = Task.Run(() => new ModManifest(version, inputs.Select(input =>
            PackageContentStamp.Measure(input, token)).ToArray(), defsHash), token);
    }

    internal static string CaptureLocalDefsHash()
    {
        if (!UnityData.IsInMainThread || !PlayDataLoader.Loaded)
            return string.Empty;

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var defTypes = GenDefDatabase.AllDefTypesWithDatabases()
            .OrderBy(t => t.FullName ?? t.Name, StringComparer.Ordinal)
            .ToArray();

        Span<byte> intBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(intBuf, defTypes.Length);
        hasher.AppendData(intBuf);

        foreach (var defType in defTypes)
        {
            AppendLengthPrefixedUtf8(hasher, defType.FullName ?? defType.Name);
            var defNames = GenDefDatabase.GetAllDefsInDatabaseForDef(defType)
                .Select(d => d?.defName ?? string.Empty)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(intBuf, defNames.Length);
            hasher.AppendData(intBuf);
            foreach (string defName in defNames)
            {
                AppendLengthPrefixedUtf8(hasher, defName);
            }
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static void AppendLengthPrefixedUtf8(IncrementalHash hasher, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(utf8);
    }

    public void Dispose()
    {
        _cancel.Cancel();
        _ = Result.ContinueWith(t => { _ = t.Exception; _cancel.Dispose(); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
