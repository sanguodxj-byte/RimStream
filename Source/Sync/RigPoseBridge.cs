using System.Reflection;
using System.Text;
using Verse;

namespace RimCoop.Sync;

internal sealed record RigPose(string Clip, byte State, float Heading, float Walk, float Turn,
    float Elapsed, float Spin, float HeadingStep, float BodyTarget, float LookTarget, float Clock,
    float Distance, float Sleep, float SleepSide, float SleepClock, float Breath, byte Steering);

// Framework-specific contract. No member or type name comes from the network.
internal static class RigPoseBridge
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Register()
    {
        try
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "GiantCreatureFramework")?
                .GetType("GiantCreatureFramework.CompGiantRig");
            if (type == null) return;
            var binding = new Binding(type);
            PawnVisualRegistry.RegisterHostDriven(1, 1, type, comp => Encode(binding.Read(comp)),
                (comp, bytes, delta) => TryDecode(bytes, out var pose) && binding.Publish(comp, pose!, delta));
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.ModCompat] Rig pose API unavailable, leaving client passive: {ex.Message}");
        }
    }

    internal static byte[] Encode(RigPose p)
    {
        byte[] name = Utf8.GetBytes(p.Clip);
        if (name.Length > SyncWireCodec.MaxDefNameBytes) throw new InvalidDataException();
        using var stream = new MemoryStream(59 + name.Length);
        using var w = new BinaryWriter(stream);
        w.Write((byte)name.Length);
        w.Write(name);
        w.Write(p.State);
        w.Write(p.Heading); w.Write(p.Walk); w.Write(p.Turn); w.Write(p.Elapsed);
        w.Write(p.Spin); w.Write(p.HeadingStep); w.Write(p.BodyTarget); w.Write(p.LookTarget);
        w.Write(p.Clock); w.Write(p.Distance); w.Write(p.Sleep); w.Write(p.SleepSide);
        w.Write(p.SleepClock); w.Write(p.Breath); w.Write(p.Steering);
        return stream.GetBuffer();
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes, out RigPose? pose)
    {
        pose = null;
        if (bytes.IsEmpty || bytes[0] > SyncWireCodec.MaxDefNameBytes ||
            bytes.Length != 59 + bytes[0] || bytes[^1] > 7) return false;
        string name;
        try { name = Utf8.GetString(bytes.Slice(1, bytes[0])); }
        catch (DecoderFallbackException) { return false; }
        byte state = bytes[1 + bytes[0]];
        var numbers = bytes[(2 + bytes[0])..];
        Span<float> f = stackalloc float[14];
        for (int i = 0; i < f.Length; i++)
        {
            f[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(numbers[(4 * i)..]);
            if (!float.IsFinite(f[i])) return false;
        }
        pose = new(name, state, f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7],
            f[8], f[9], f[10], f[11], f[12], f[13], bytes[^1]);
        return true;
    }

    internal sealed class Binding
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly FieldInfo clip, state, context, heading, walk, turn, elapsed, spin, step,
            body, look, clock, distance, moving, targeting, combat, steeringState, steeringStep,
            sleep, side, sleepClock, breath, blendDuration;
        private readonly MethodInfo publish, flush;

        internal Binding(Type type)
        {
            static FieldInfo Require(Type owner, string name, Type? expected = null)
            {
                FieldInfo? f = null;
                for (Type? cur = owner; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    f = cur.GetField(name, Fields | BindingFlags.DeclaredOnly);
                    if (f != null) break;
                }
                if (f == null || f.IsInitOnly || (expected != null && f.FieldType != expected))
                    throw new MissingFieldException(owner.FullName, name);
                return f;
            }
            static MethodInfo RequireMethod(Type owner, string name, Type[] parameterTypes)
            {
                for (Type? cur = owner; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var m = cur.GetMethod(name, Fields | BindingFlags.DeclaredOnly, binder: null, types: parameterTypes, modifiers: null);
                    if (m != null) return m;
                }
                throw new MissingMethodException(owner.FullName, name);
            }
            clip = Require(type, "currentClip");
            state = Require(type, "animState");
            context = Require(type, "currentSteeringCtx");
            if (!typeof(Def).IsAssignableFrom(clip.FieldType) || !state.FieldType.IsEnum || !context.FieldType.IsValueType)
                throw new InvalidOperationException("Unexpected rig field types");
            FieldInfo Scalar(string name) => Require(type, name, typeof(float));
            FieldInfo Steering(string name, Type? fieldType = null) => Require(context.FieldType, name, fieldType ?? typeof(float));
            heading = Scalar("currentHeadingDeg");
            walk = Scalar("walkCyclePhaseTicks");
            turn = Scalar("turnCyclePhaseTicks");
            elapsed = Scalar("oneShotElapsedTicks");
            spin = Scalar("continuousSpinTicks");
            step = Scalar("lastStepHeadingDeltaDeg");
            sleep = Scalar("sleepCurlProgress01");
            side = Scalar("sleepCurlSideSign");
            sleepClock = Scalar("sleepIdleClockTicks");
            breath = Scalar("sleepBreathTicks");
            blendDuration = Scalar("blendDurationTicks");
            body = Steering("DesiredBodyHeadingDeg");
            look = Steering("DesiredLookHeadingDeg");
            clock = Steering("ContinuousTicks");
            distance = Steering("MovedDistanceCells");
            moving = Steering("IsMoving", typeof(bool));
            targeting = Steering("HasExplicitLookTarget", typeof(bool));
            combat = Steering("IsCombatTarget", typeof(bool));
            steeringState = Steering("AnimState", state.FieldType);
            steeringStep = Steering("LastBodyHeadingStepDeg");
            publish = RequireMethod(type, "EvaluateCurrentPoseAndPublish", [typeof(float)]);
            flush = RequireMethod(type, "FlushPendingDynamicMeshesOnMainThread", [typeof(bool)]);
        }

        internal RigPose Read(ThingComp comp)
        {
            static float Number(FieldInfo field, object owner)
            {
                float value = (float)field.GetValue(owner)!;
                return float.IsFinite(value) ? value : throw new InvalidDataException(field.Name);
            }
            var ctx = context.GetValue(comp)!;
            string name = (clip.GetValue(comp) as Def)?.defName ?? "";
            if (Encoding.UTF8.GetByteCount(name) > SyncWireCodec.MaxDefNameBytes)
                throw new InvalidDataException("Rig clip name too long");
            byte flags = (byte)((moving.GetValue(ctx) is true ? 1 : 0) |
                (targeting.GetValue(ctx) is true ? 2 : 0) | (combat.GetValue(ctx) is true ? 4 : 0));
            return new(name, Convert.ToByte(state.GetValue(comp)), Number(heading, comp),
                Number(walk, comp), Number(turn, comp), Number(elapsed, comp), Number(spin, comp),
                Number(step, comp), Number(body, ctx), Number(look, ctx), Number(clock, ctx),
                Number(distance, ctx), Number(sleep, comp), Number(side, comp),
                Number(sleepClock, comp), Number(breath, comp), flags);
        }

        private Def? ResolveClip(string name)
        {
            var result = GenDefDatabase.GetDefSilentFail(clip.FieldType, name);
            // Runtime-generated reverse transitions do not enter DefDatabase.
            const string suffix = "_TimeReversed";
            if (result == null && name.EndsWith(suffix, StringComparison.Ordinal) &&
                GenDefDatabase.GetDefSilentFail(clip.FieldType, name[..^suffix.Length]) is { } original)
                result = clip.FieldType.GetMethod("GetOrCreateTimeReversed", Type.EmptyTypes)?.Invoke(original, null) as Def;
            return result;
        }

        internal bool RestoreInputs(ThingComp comp, RigPose p)
        {
            object mode = Enum.ToObject(state.FieldType, p.State);
            if (!Enum.IsDefined(state.FieldType, mode)) return false;
            Def? active = clip.GetValue(comp) as Def;
            if (p.Clip.Length == 0) active = null;
            else if (active?.defName != p.Clip && (active = ResolveClip(p.Clip)) == null)
            {
                Log.WarningOnce($"[RimCoop.ModCompat] Missing rig clip {p.Clip}, keeping the last pose", 7210922);
                return false;
            }
            object ctx = context.GetValue(comp)!;
            body.SetValue(ctx, p.BodyTarget);
            look.SetValue(ctx, p.LookTarget);
            clock.SetValue(ctx, p.Clock);
            distance.SetValue(ctx, p.Distance);
            moving.SetValue(ctx, (p.Steering & 1) != 0);
            targeting.SetValue(ctx, (p.Steering & 2) != 0);
            combat.SetValue(ctx, (p.Steering & 4) != 0);
            steeringState.SetValue(ctx, mode);
            steeringStep.SetValue(ctx, p.HeadingStep);
            context.SetValue(comp, ctx);
            state.SetValue(comp, mode);
            clip.SetValue(comp, active);
            heading.SetValue(comp, p.Heading);
            walk.SetValue(comp, p.Walk);
            turn.SetValue(comp, p.Turn);
            elapsed.SetValue(comp, p.Elapsed);
            spin.SetValue(comp, p.Spin);
            step.SetValue(comp, p.HeadingStep);
            sleep.SetValue(comp, p.Sleep);
            side.SetValue(comp, p.SleepSide);
            sleepClock.SetValue(comp, p.SleepClock);
            breath.SetValue(comp, p.Breath);
            // Do not blend from stale poses reconstructed by a load or inspect refresh.
            blendDuration.SetValue(comp, 0f);
            return true;
        }

        internal bool Publish(ThingComp comp, RigPose p, float delta)
        {
            if (!RestoreInputs(comp, p)) return false;
            publish.Invoke(comp, [delta]);
            // The local simulation never refreshes the footprint used by viewport culling.
            flush.Invoke(comp, [true]);
            return true;
        }
    }
}
