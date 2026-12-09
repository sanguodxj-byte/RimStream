namespace RimStream.Sync;

// Reduction over one peer and the current projected frame. No wall-clock expiry or
// "assume ready after N attempts"; an unready draw never delays unrelated ready draws.
internal static class FrameAdmission
{
    public static DrawEntry[] Select(IReadOnlyList<DrawEntry> draws, PeerAssetState state, out int deferred)
    {
        var accepted = new DrawEntry[draws.Count];
        int n = 0;
        foreach (var draw in draws)
        {
            if (!state.SentMeshes.ContainsKey(draw.MeshId) || state.PendingMeshes.Contains(draw.MeshId) ||
                !state.SentMaterials.ContainsKey(draw.MaterialId) || state.PendingMaterials.Contains(draw.MaterialId))
                continue;
            bool ready = true;
            if (draw.Overrides is { } props)
            {
                foreach (var p in props)
                {
                    if (p.Kind == PropValueKind.Texture &&
                        (p.TextureId < 0 || (p.TextureId > 0 && !state.SentTextures.ContainsKey(p.TextureId))))
                    {
                        ready = false;
                        break;
                    }
                }
            }
            if (ready) accepted[n++] = draw;
        }
        deferred = draws.Count - n;
        if (n != accepted.Length) Array.Resize(ref accepted,n);
        return accepted;
    }
}
