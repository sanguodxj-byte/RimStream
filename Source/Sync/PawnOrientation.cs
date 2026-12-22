using System.Reflection;
using Verse;

namespace RimCoop.Sync;

// A mod's continuous facing is independent of Rot4, path direction and body tilt.
internal static class PawnOrientation
{
    private static readonly Dictionary<Type, PropertyInfo?> Angles = new();

    private static PropertyInfo? Angle(Pawn pawn)
    {
        Type type = pawn.GetType();
        if (type == typeof(Pawn)) return null;
        if (!Angles.TryGetValue(type, out var prop))
        {
            try
            {
                prop = type.GetProperty("Angle", BindingFlags.Instance | BindingFlags.Public, null,
                    typeof(float), Type.EmptyTypes, null);
                if (prop?.GetMethod?.IsPublic != true || prop.SetMethod?.IsPublic != true) prop = null;
            }
            catch (AmbiguousMatchException) { prop = null; }
            Angles[type] = prop;
        }
        return prop;
    }

    internal static float? Read(Pawn pawn)
    {
        try { return Angle(pawn)?.GetValue(pawn) is float f && float.IsFinite(f) ? f : null; }
        catch (TargetInvocationException) { return null; }
    }

    internal static void Apply(Pawn pawn, float facing)
    {
        if (!float.IsFinite(facing) || Angle(pawn) is not { } prop) return;
        try
        {
            if (prop.GetValue(pawn) is float current && (!float.IsFinite(current) || Math.Abs(current - facing) > .01f))
                prop.SetValue(pawn, facing);
        }
        catch (TargetInvocationException ex)
        {
            Log.WarningOnce($"[RimCoop.ModCompat] Could not align {pawn.GetType()}: {ex.GetBaseException().Message}", 7210920);
        }
    }
}
