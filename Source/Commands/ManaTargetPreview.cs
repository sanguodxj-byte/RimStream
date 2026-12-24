using System.Reflection;
using RimCoop.Sync;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

internal sealed class ManaTargetPreview(Assembly assembly) : TargetVisualBridge.Provider(1, assembly)
{
    internal override TargetVisualHint? Capture(Delegate action, Pawn caster) =>
        ReadAim(action, caster, out _, out _);

    private TargetVisualHint? ReadAim(Delegate action, Pawn caster, out object? context, out bool prepares)
    {
        context = null;
        prepares = true;
        object? closure = action.Target;
        IntVec3 first = IntVec3.Invalid;
        // The second target of a line captures its first cell and the outer
        // closure. Only inspect fields belonging to the local aim helper.
        for (int i = 0; i < 3 && closure != null; i++)
        {
            var t = closure.GetType();
            if (t.DeclaringType?.FullName != "ManaOdyssey.ManaAim") return null;
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fields.FirstOrDefault(f => f.FieldType == typeof(IntVec3) && f.Name == "start")?.GetValue(closure) is IntVec3 cell)
                first = cell;
            if (fields.FirstOrDefault(f => f.FieldType == typeof(bool) && f.Name == "prepares")?.GetValue(closure) is bool p)
                prepares = p;
            if (fields.FirstOrDefault(f => f.FieldType.FullName == "ManaOdyssey.SpellContext")?.GetValue(closure) is { } ctx)
            {
                if (ctx.GetType().GetField("caster")?.GetValue(ctx) != caster ||
                    ctx.GetType().GetField("spell")?.GetValue(ctx) is not Def spell) return null;
                context = ctx;
                return first.IsValid ? new(Channel, spell.defName, first.x, first.z) : new(Channel, spell.defName);
            }
            closure = fields.FirstOrDefault(f => f.FieldType.DeclaringType == t.DeclaringType)?.GetValue(closure);
        }
        return null;
    }

    private static FieldInfo? FindField(Type type, string name, Type? assignableTo = null)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var f = cur.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null && (assignableTo == null || assignableTo.IsAssignableFrom(f.FieldType)))
                return f;
        }
        return null;
    }

    private static ThingComp? FindUniqueComp(Pawn caster, Type compBaseType)
    {
        ThingComp? match = null;
        if (caster.AllComps != null)
        {
            for (int i = 0; i < caster.AllComps.Count; i++)
            {
                var c = caster.AllComps[i];
                if (c == null || !compBaseType.IsInstanceOfType(c)) continue;
                if (match != null) return null;
                match = c;
            }
        }
        return match;
    }

    private Action CreateDismissPrepared(Type compManaCastType, ThingComp comp, Def expectedSpell)
    {
        var handleField = FindField(compManaCastType, "prepared");
        var spellField = FindField(compManaCastType, "preparedSpell");
        var jobField = FindField(compManaCastType, "preparedJob");
        var stepField = FindField(compManaCastType, "preparedStep");
        var overField = FindField(compManaCastType, "preparedOver");
        var spotField = FindField(compManaCastType, "preparedSpot");
        var forgetMethod = compManaCastType.GetMethod("Forget",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        var dismissMethod = handleField?.FieldType.GetMethod("Dismiss",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(float)], null);
        var stopMethod = handleField?.FieldType.GetMethod("Stop",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

        return () =>
        {
            try
            {
                if (jobField?.GetValue(comp) is int activeJob && activeJob >= 0) return;
                if (spellField?.GetValue(comp) is Def activeSpell && !ReferenceEquals(activeSpell, expectedSpell)) return;
                if (handleField?.GetValue(comp) is { } fx)
                {
                    if (dismissMethod != null) dismissMethod.Invoke(fx, [0.22f]);
                    else stopMethod?.Invoke(fx, null);
                }
                if (forgetMethod != null)
                {
                    forgetMethod.Invoke(comp, null);
                }
                else
                {
                    if (handleField != null && handleField.FieldType.IsValueType)
                        handleField.SetValue(comp, Activator.CreateInstance(handleField.FieldType));
                    else
                        handleField?.SetValue(comp, null);
                    spellField?.SetValue(comp, null);
                    stepField?.SetValue(comp, null);
                    overField?.SetValue(comp, null);
                    spotField?.SetValue(comp, null);
                    jobField?.SetValue(comp, -1);
                }
            }
            catch (Exception ex) { TargetVisualBridge.Warn(Channel, ex); }
        };
    }

    internal override Action<LocalTargetInfo>? HostPreview(Delegate action, TargetVisualHint hint, Pawn caster, Map map)
    {
        if (ReadAim(action, caster, out var ctx, out bool prepares) != hint || !prepares || ctx == null ||
            Assembly.GetType("ManaOdyssey.CompManaCast") is not { } type ||
            Assembly.GetType("ManaOdyssey.ManaAim") is not { } aim ||
            FindUniqueComp(caster, type) is not { } comp ||
            ctx.GetType().GetField("spell")?.GetValue(ctx) is not Def spell ||
            FindField(spell.GetType(), "cast")?.GetValue(spell) is not { } cast) return null;
        var prepare = type.GetMethod("Prepare", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [ctx.GetType(), typeof(Pawn), typeof(Vector3?)], null);
        var mode = FindField(cast.GetType(), "aim")?.GetValue(cast)?.ToString();
        var middle = aim.GetMethod("LineMiddle", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        var first = new IntVec3(hint.StartX, 0, hint.StartZ);
        if (prepare == null || string.IsNullOrEmpty(mode) ||
            (hint.StartX >= 0 && (mode != "Line" || !first.InBounds(map) || middle == null))) return null;
        // Prepare normally faces the local mouse. Restore direction from the remote
        // point without changing the host's mouse, selection or active targeter.
        var handle = FindField(type, "prepared");
        var step = FindField(type, "preparedStep");
        var job = FindField(type, "preparedJob");
        var ahead = FindField(type, "preparedAhead");
        var stand = step == null ? null : FindField(step.FieldType, "stand");
        var distance = step == null ? null : FindField(step.FieldType, "ahead");
        var rotate = handle?.FieldType.GetMethod("Stand", [typeof(float)]);
        var offset = handle?.FieldType.GetMethod("SetOffset", [typeof(Vector3)]);
        var current = FindField(type, "current");
        return point =>
        {
            if (!caster.Spawned || caster.Dead || caster.Downed || caster.Map != map ||
                !ReferenceEquals(FindUniqueComp(caster, type), comp) || job?.GetValue(comp) is int active && active >= 0 ||
                current?.GetValue(comp) != null || !point.IsValid || !point.Cell.InBounds(map)) return;
            var spot = point.Cell.ToVector3Shifted();
            spot.y = 0;
            if (hint.StartX >= 0 && middle!.Invoke(null, [ctx, first, point]) is Vector3 center) spot = center;
            prepare.Invoke(comp, [ctx, mode == "Thing" ? point.Thing as Pawn : null, spot]);
            if (step?.GetValue(comp) is not { } visualStep || handle?.GetValue(comp) is not { } fx) return;
            bool upright = stand?.GetValue(visualStep) is true;
            bool forward = distance?.GetValue(visualStep) is float length && length > 0;
            if (!upright && !forward) return;
            var direction = spot - caster.DrawPos;
            direction.y = 0;
            if (direction.sqrMagnitude < 0.01f) return;
            if (upright) rotate?.Invoke(fx, [direction.AngleFlat()]);
            if (forward && ahead?.GetValue(comp) is float amount)
                offset?.Invoke(fx, [direction.normalized * amount]);
        };
    }

    internal override Action? HostPreviewStop(Delegate action, TargetVisualHint hint, Pawn caster, Map map)
    {
        if (ReadAim(action, caster, out var ctx, out bool prepares) != hint || !prepares || ctx == null ||
            Assembly.GetType("ManaOdyssey.CompManaCast") is not { } type ||
            FindUniqueComp(caster, type) is not { } comp ||
            ctx.GetType().GetField("spell")?.GetValue(ctx) is not Def spell) return null;
        return CreateDismissPrepared(type, comp, spell);
    }

    internal override TargetVisualBridge.Preview? Resolve(TargetVisualHint hint, Pawn caster, Map map)
    {
        if (Assembly.GetType("ManaOdyssey.ManaAim", throwOnError: false) is not { } aim ||
            Assembly.GetType("ManaOdyssey.SpellDef", throwOnError: false) is not { } spellType ||
            Assembly.GetType("ManaOdyssey.ManaCastUtility", throwOnError: false) is not { } utility ||
            Assembly.GetType("ManaOdyssey.CompManaCast", throwOnError: false) is not { } compManaCastType ||
            GenDefDatabase.GetDefSilentFail(spellType, hint.Definition) is not { } spell) return null;
        var cast = FindField(spell.GetType(), "cast")?.GetValue(spell);
        if (cast == null) return null;
        string? mode = FindField(cast.GetType(), "aim")?.GetValue(cast)?.ToString();
        if (string.IsNullOrEmpty(mode)) return null;
        var first = new IntVec3(hint.StartX, 0, hint.StartZ);
        bool second = hint.StartX >= 0;
        if (second && (mode != "Line" || !first.InBounds(map))) return null;
        var ctx = utility.GetMethod("ContextFor", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(Pawn), spellType], null)?.Invoke(null, [caster, spell]);
        if (ctx == null) return null;
        var comp = FindUniqueComp(caster, compManaCastType);
        if (comp == null) return null;
        var prepare = comp.GetType().GetMethod("Prepare", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [ctx.GetType(), typeof(Pawn), typeof(Vector3?)], null);
        MethodInfo? Bind(string method) => aim.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        var reach = Bind("DrawReach");
        var check = Bind("Check");
        var info = Bind("InfoFor");
        var preview = Bind("Preview");
        var lineEnd = Bind("LineEnd");
        var lineFits = Bind("LineFits");
        var middle = Bind("LineMiddle");
        var label = Bind("Label");
        if (reach == null || check == null || info == null || preview == null || lineEnd == null || middle == null || label == null)
            return null;
        var dismissPrepared = CreateDismissPrepared(compManaCastType, comp, spell);
        bool enabled = true;
        void Draw(Action callback)
        {
            if (!enabled || !caster.Spawned || caster.Map != map || Find.CurrentMap != map) return;
            try
            {
                enabled = ClientAnimationDriver.RunVisualRenderNodeCompTickSafely(aim, callback);
                if (!enabled) dismissPrepared();
            }
            catch (Exception ex) { enabled = false; dismissPrepared(); TargetVisualBridge.Warn(Channel, ex); }
        }

        void Highlight(LocalTargetInfo t) => Draw(() =>
        {
            if (!t.IsValid || !t.Cell.InBounds(map)) return;
            if (!second && check.Invoke(null, [ctx, t, null]) is not true) return;
            if (mode != "Direction") GenDraw.DrawTargetHighlight(t);
            if (mode == "Line" && !second) return;
            object? end = second ? lineEnd.Invoke(null, [ctx, first, t.Cell]) : IntVec3.Invalid;
            var data = info.Invoke(null, [ctx, second ? new LocalTargetInfo(first) : t, end]);
            preview.Invoke(null, [ctx, data]);
        });
        void Update(LocalTargetInfo t) => Draw(() =>
        {
            var spot = second ? middle.Invoke(null, [ctx, first, t]) : null;
            Pawn? on = mode == "Thing" && t.Thing is Pawn target && check.Invoke(null, [ctx, t, null]) is true
                ? target : null;
            if (!ManaPresentationAdapter.IsHolding(map, caster.thingIDNumber, hint.Definition))
                prepare?.Invoke(comp, [ctx, on, spot]);
            reach.Invoke(null, [ctx, caster.Position]);
        });
        void Label(LocalTargetInfo t) => Draw(() =>
        {
            if (mode == "Line")
                Widgets.MouseAttachedLabel((second ? "MO_Aim_LineEnd" : "MO_Aim_LineStart").Translate(spell.LabelCap.Named("SPELL")));
            else label.Invoke(null, [ctx, t]);
        });
        bool Validate(LocalTargetInfo t)
        {
            if (!t.IsValid || !caster.Spawned || caster.Map != map || !t.Cell.InBounds(map)) return false;
            // Keep the targeter open on an invalid click. The host still validates
            // the live target before committing. A missing optional API defers to it.
            try
            {
                return second ? lineFits == null || lineFits.Invoke(null, [ctx, first, t]) is true
                              : check.Invoke(null, [ctx, t, null]) is true;
            }
            catch (Exception ex) { TargetVisualBridge.Warn(Channel, ex); return true; }
        }
        return new(Highlight, Update, Label, Validate, dismissPrepared);
    }
}
