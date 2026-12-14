using System.Text.Json;
using RimStream.Net;
using static OfflineSession;

internal static class WorkshopChecks
{
    internal sealed record Package(string Workshop, string PackageId, string Name, string Root, string[] Folders, Guid[] Modules);

    internal static void Run(string folder, Action<string,Action> run)
    {
        var packages = JsonSerializer.Deserialize<Package[]>(File.ReadAllText(Path.Combine(folder,"samples.json")))!;
        var vectors = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(Path.Combine(folder,"vectors.json")))!;
        if (packages.Length == 0) throw new InvalidDataException("No Workshop packages");
        var entries = new List<ModEntry>();
        foreach (var pkg in packages)
        {
            run($"Workshop.{pkg.Workshop}.Manifest", () =>
            {
                var source = new PackageSource(pkg.PackageId,pkg.Name,pkg.Root,pkg.Folders,pkg.Modules);
                var entry = PackageContentStamp.Measure(source,CancellationToken.None);
                var manifest = new ModManifest("1.7",[entry]);
                RoundTrip(new ModManifest("1.7",[PackageContentStamp.MeasureFast(source)]));
                var other = entry with { ContentHash = new string(entry.ContentHash[0]=='0' ? '1' : '0',64) };
                RoundTrip(manifest);
                Require(ModManifest.EvaluateCompatibility(manifest,new ModManifest("1.7",[other]),
                    out _,out _,out var report) && !report.IsExactMatch &&
                    report.ContentMismatches.SequenceEqual(new[]{pkg.PackageId}),"content change unreported");
                entries.Add(entry);
            });
        }
        foreach (var row in vectors)
        {
            if (row.Length!=4 || row.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("Invalid Workshop row");
            run($"Workshop.{row[0]}.{row[2]}.{row[3]}", () =>
            {
                if (row[2] == "WorldObjectComp") WorldRelayChecks.Exercise(row[3]);
                else PawnRelayChecks.Exercise(row[2],row[3]);
            });
        }
        // Same package ID can have multiple Workshop releases. Never silently combine them.
        foreach (var group in entries.GroupBy(e=>e.NormalizedPackageId).Where(g=>g.Count()>1))
            run("Workshop.Duplicate."+group.Key, () =>
            {
                try { _ = new ModManifest("1.7",group.ToList()); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("duplicate package accepted");
            });
        var unique = entries.DistinctBy(e=>e.NormalizedPackageId).ToArray();
        if (unique.Length is > 1 and <= ModManifest.MaxMods)
            run("Workshop.ManifestBatch", () =>
            {
                var host = new ModManifest("1.7",unique);
                RoundTrip(host);
                var client = new ModManifest("1.7",unique.Reverse().ToArray());
                Require(ModManifest.EvaluateCompatibility(host,client,out _,out _,out var diff) && diff.OrderDiffers
                    && diff.ContentMismatches.Count==0 && !diff.IsExactMatch,"order change missed");
            });
        File.WriteAllText(Path.Combine(folder,"measured.json"),JsonSerializer.Serialize(entries));
    }

    private static void RoundTrip(ModManifest manifest)
    {
        var bytes = HandshakeCodec.EncodeHello(new(HandshakeCodec.CurrentProtocolVersion,Guid.NewGuid(),"测试",manifest));
        Require(HandshakeCodec.TryDecodeHello(bytes,out var hello) && hello != null &&
            hello.Manifest.ActiveMods.SequenceEqual(manifest.ActiveMods) &&
            ModManifest.EvaluateCompatibility(manifest,hello.Manifest,out _,out _,out var report) &&
            report.IsExactMatch,"manifest wire roundtrip");
    }
}
