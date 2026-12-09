namespace RimStream.Sync;

// Sender-side only: "queued" never means received, decoded or uploaded on the peer.
internal readonly record struct TextureDependency(int Id, int Generation);
internal enum MaterialDecision { MissingTexture, AlreadyQueued, Send }

internal sealed class MaterialDeliveryBook
{
    private readonly Dictionary<int, int> _queuedTextures;
    private readonly Dictionary<int, int> _queuedMaterials;
    private readonly Dictionary<int, TextureDependency[]> _bindings = new();

    public MaterialDeliveryBook(Dictionary<int, int> queuedTextures, Dictionary<int, int> queuedMaterials)
        => (_queuedTextures, _queuedMaterials) = (queuedTextures, queuedMaterials);

    public MaterialDecision Decide(int id, int version, ReadOnlySpan<TextureDependency> dependencies)
    {
        foreach (var dep in dependencies)
            if (dep.Id <= 0 || !_queuedTextures.TryGetValue(dep.Id, out var gen) || gen != dep.Generation)
                return MaterialDecision.MissingTexture;
        return _queuedMaterials.TryGetValue(id, out var seen) && seen == version &&
               _bindings.TryGetValue(id, out var bound) && dependencies.SequenceEqual(bound)
               ? MaterialDecision.AlreadyQueued : MaterialDecision.Send;
    }

    // Commit only after the material packet is admitted to the reliable FIFO.
    public void Finish(int id, int version, ReadOnlySpan<TextureDependency> dependencies, bool enqueued)
    {
        if (!enqueued) return;
        _bindings[id] = dependencies.ToArray();
        _queuedMaterials[id] = version;
    }
}
