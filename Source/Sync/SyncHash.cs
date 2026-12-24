using System.Runtime.CompilerServices;
using UnityEngine;

namespace RimCoop.Sync;

/// <summary>
/// Shared 64-bit FNV-1a hash primitives for deterministic state signatures, integrity digests,
/// and cross-end reference batches across <c>RimCoop.Sync</c>.
/// </summary>
public static class SyncHash
{
    public const ulong OffsetBasis = 14695981039346656037UL;
    public const ulong Prime = 1099511628211UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mix(ref ulong hash, ulong value)
    {
        hash = unchecked((hash ^ value) * Prime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mix(ref ulong hash, uint value)
    {
        hash = unchecked((hash ^ value) * Prime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mix(ref ulong hash, int value)
    {
        hash = unchecked((hash ^ (uint)value) * Prime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mix(ref ulong hash, bool value)
    {
        hash = unchecked((hash ^ (value ? 1UL : 0UL)) * Prime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MixFloatBits(ref ulong hash, float value)
    {
        hash = unchecked((hash ^ (uint)BitConverter.SingleToInt32Bits(value)) * Prime);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MixColorBits(ref ulong hash, Color color)
    {
        MixFloatBits(ref hash, color.r);
        MixFloatBits(ref hash, color.g);
        MixFloatBits(ref hash, color.b);
        MixFloatBits(ref hash, color.a);
    }

    /// <summary>
    /// Mixes all UTF-16 characters without emitting a sentinel for empty strings
    /// (preserves exact compatibility with <see cref="SyncPerfTuning.ComputeFnv1a64"/> and <see cref="WorldReferenceBatch"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MixStringChars(ref ulong hash, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        for (int i = 0; i < text.Length; i++)
            hash = unchecked((hash ^ text[i]) * Prime);
    }

    /// <summary>
    /// Mixes all UTF-16 characters, emitting a <c>0</c> sentinel when <paramref name="text"/> is null or empty
    /// (preserves exact compatibility with <see cref="SectorIntegrityReconciler"/> digests).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MixStringOrZero(ref ulong hash, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            Mix(ref hash, 0UL);
            return;
        }
        for (int i = 0; i < text.Length; i++)
            Mix(ref hash, text[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeString(string? text)
    {
        ulong hash = OffsetBasis;
        MixStringChars(ref hash, text);
        return hash;
    }
}
