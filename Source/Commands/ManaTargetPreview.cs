using System.Reflection;
using RimCoop.Sync;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

internal sealed class ManaTargetPreview(Assembly assembly) : TargetVisualBridge.Provider(1, assembly)
{
    internal override TargetVisualHint? Capture(Delegate action, Pawn caster)
    {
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
            if (fields.FirstOrDefault(f => f.FieldType.FullName == "ManaOdyssey.SpellContext")?.GetValue(closure) is { } ctx)
            {
                if (ctx.GetType().GetField("caster")?.GetValue(ctx) != caster ||
                    ctx.GetType().GetField("spell")?.GetValue(ctx) is not Def spell) return null;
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
        var middle = Bind("LineMiddle");
        var label = Bind("Label");
        if (reach == null || check == null || info == null || preview == null || lineEnd == null || middle == null || label == null)
            return null;
        bool enabled = true;
        void Draw(Action callback)
        {
            if (!enabled || !caster.Spawned || caster.Map != map || Find.CurrentMap != map) return;
            try
            {
                enabled = ClientAnimationDriver.RunVisualRenderNodeCompTickSafely(aim, callback);
            }
            catch (Exception ex) { enabled = false; TargetVisualBridge.Warn(Channel, ex); }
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
            prepare?.Invoke(comp, [ctx, on, spot]);
            reach.Invoke(null, [ctx, caster.Position]);
        });
        void Label(LocalTargetInfo t) => Draw(() =>
        {
            if (mode == "Line")
                Widgets.MouseAttachedLabel((second ? "MO_Aim_LineEnd" : "MO_Aim_LineStart").Translate(spell.LabelCap.Named("SPELL")));
            else label.Invoke(null, [ctx, t]);
        });
        return new(Highlight, Update, Label);
    }
}
