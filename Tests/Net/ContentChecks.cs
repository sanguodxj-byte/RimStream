using RimStream.Net;
using System.Security.Cryptography;
using System.Text;

internal static class ContentChecks
{
    internal static ModEntry Mod(string id, string name) => new(id, name,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToLowerInvariant()))));

    internal static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        string a = Path.Combine(root, "host"), b = Path.Combine(root, "guest");
        var mvid = Guid.NewGuid();
        try
        {
            Install(a, false);
            Install(b, true);
            var before = Measure(a);
            check(before.ContentHash == Measure(b).ContentHash,
                "Equal packages under different paths and file order give identical content fingerprints");

            var inactive = new PackageSource("mod","mod",b,[],[]);
            var active = inactive with { LoadFolders = [b] };
            var zero = PackageContentStamp.Measure(inactive,default);
            check(zero.ContentHash == PackageContentStamp.Measure(inactive with { Root=a },default).ContentHash,
                "A conditional add-on with zero active folders hashes independently of location");
            check(zero.ContentHash != PackageContentStamp.Measure(active,default).ContentHash,
                "Full identity distinguishes all conditions inactive from explicit package root");
            check(PackageContentStamp.MeasureFast(inactive).ContentHash != PackageContentStamp.MeasureFast(active).ContentHash,
                "Fast identity distinguishes all conditions inactive from explicit package root");
            string xml = Path.Combine(b, "Defs", "things.xml");
            var timestamp = File.GetLastWriteTimeUtc(xml);
            File.WriteAllText(xml, "<X>B</X>");
            File.SetLastWriteTimeUtc(xml, timestamp);
            var modified = Measure(b);
            check(before.ContentHash != modified.ContentHash &&
                ModManifest.EvaluateCompatibility(new("game", [before]), new("game", [modified]), out var reason, out _, out var report) &&
                reason == RejectReason.None && report.ContentMismatches.Count == 1,
                "Changed Def bytes with identical id, timestamp and size are detected in compatibility report");
            File.WriteAllText(xml, "<X>A</X>");

            var folder = Path.Combine(b, "1.7");
            check(before.ContentHash != PackageContentStamp.Measure(
                new("mod", "mod", b, [b, folder], [mvid]), default).ContentHash,
                "Load folder precedence contributes to identity");
            check(before.ContentHash != PackageContentStamp.Measure(
                new("mod", "mod", b, [folder, b], [Guid.NewGuid()]), default).ContentHash,
                "Loaded module identity contributes even when package bytes match");

            string externalDir = Path.Combine(root, "RimUnity", "Embedded");
            Directory.CreateDirectory(externalDir);
            var withExternal = PackageContentStamp.Measure(
                new("mod", "mod", b, [folder, b, externalDir], [mvid]), default);
            check(withExternal.ContentHash == before.ContentHash,
                "External runtime load folders outside package root are ignored without hash drift");

            File.AppendAllText(Path.Combine(b, "Assets.zip"), "x");
            check(before.ContentHash != Measure(b).ContentHash, "Changes to packed assets contribute to identity");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            bool stopped = false;
            try { PackageContentStamp.Measure(new("mod", "mod", b, [b], []), cancelled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            check(stopped, "Cancelled fingerprint does not produce an admissible manifest");

            // MeasureFast in-memory fingerprint checks
            var fastA = PackageContentStamp.MeasureFast(
                new("mod", "mod", a, [Path.Combine(a, "1.7"), a], [mvid]));
            var fastB = PackageContentStamp.MeasureFast(
                new("mod", "mod", b, [Path.Combine(b, "1.7"), b], [mvid]));
            check(fastA.ContentHash == fastB.ContentHash,
                "MeasureFast produces identical fingerprint across install roots");

            var fastReordered = PackageContentStamp.MeasureFast(
                new("mod", "mod", b, [b, Path.Combine(b, "1.7")], [mvid]));
            check(fastReordered.ContentHash != fastA.ContentHash,
                "MeasureFast detects load folder precedence changes");

            var fastChangedMvid = PackageContentStamp.MeasureFast(
                new("mod", "mod", b, [Path.Combine(b, "1.7"), b], [Guid.NewGuid()]));
            check(fastChangedMvid.ContentHash != fastA.ContentHash,
                "MeasureFast detects assembly module version changes");

            var fastWithExternal = PackageContentStamp.MeasureFast(
                new("mod", "mod", b, [Path.Combine(b, "1.7"), b, externalDir], [mvid]));
            check(fastWithExternal.ContentHash == fastA.ContentHash,
                "MeasureFast ignores external runtime load folders outside package root");

            string longName = new string('中', 120); // 360 UTF-8 bytes > 256 limit
            var fastLong = PackageContentStamp.MeasureFast(
                new("long.mod", longName, b, [b], [mvid]));
            var longManifest = new ModManifest("1.7.5028 rev893", [fastLong]);
            byte[] encodedHello = HandshakeCodec.EncodeHello(
                new HelloPayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), "Player", longManifest));
            check(Encoding.UTF8.GetByteCount(fastLong.Name) <= ModManifest.MaxStringBytes && encodedHello.Length > 0,
                "MeasureFast truncates overlong UTF-8 mod names cleanly for EncodeHello");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        ModEntry Measure(string dir) => PackageContentStamp.Measure(
            new("mod", "mod", dir, [Path.Combine(dir, "1.7"), dir], [mvid]), default);

        static void Install(string dir, bool reverse)
        {
            Directory.CreateDirectory(Path.Combine(dir, "1.7"));
            Directory.CreateDirectory(Path.Combine(dir, "Defs"));
            if (!reverse) File.WriteAllText(Path.Combine(dir, "Assets.zip"), "archive");
            File.WriteAllText(Path.Combine(dir, "Defs", "things.xml"), "<X>A</X>");
            if (reverse) File.WriteAllText(Path.Combine(dir, "Assets.zip"), "archive");
        }
    }
}
