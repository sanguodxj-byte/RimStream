using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

// A mirror must never run the native holder's delayed spawn/destruction callback.
internal sealed class ContainerOrderWindow : Window
{
    internal readonly record struct Row(int Id, string Label, bool Inside);
    private readonly Func<IReadOnlyList<Row>?> read;
    private readonly Func<int, bool, bool, InteractionOrder> order;
    private readonly string caption;
    private Vector2 scroll;

    internal ContainerOrderWindow(string caption, Func<IReadOnlyList<Row>?> read,
        Func<int, bool, bool, InteractionOrder> order)
    {
        this.caption = caption;
        this.read = read;
        this.order = order;
        doCloseX = true;
        closeOnClickedOutside = true;
        absorbInputAroundWindow = true;
        forcePause = false;
    }

    public override Vector2 InitialSize => new(560f, 470f);

    public override void DoWindowContents(Rect rect)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || read() is not { } rows)
        {
            Close(false);
            return;
        }
        Widgets.Label(new Rect(0, 0, rect.width - 35, 32), caption);
        if (rows.Count == 0)
        {
            Widgets.Label(new Rect(0, 45, rect.width, 40), "RimCoop_ContainerEmpty".Translate());
            return;
        }
        Rect view = new(0, 0, rect.width - 22, rows.Count * 42f);
        Widgets.BeginScrollView(new Rect(0, 40, rect.width, rect.height - 44), ref scroll, view);
        try
        {
            float y = 0;
            foreach (var row in rows)
            {
                Widgets.Label(new Rect(0, y + 5, view.width - 235, 30), row.Label);
                if (!CoopPresenceManager.IsLocalSpectator)
                {
                    if (Widgets.ButtonText(new Rect(view.width - 230, y, 110, 34),
                        (row.Inside ? "RimCoop_ReleaseMember" : "RimCoop_StoreMember").Translate()))
                        ContainerOrder.Submit(order(row.Id, row.Inside, false), ContainerTransferInput.WindowRow);
                    if (row.Inside && Widgets.ButtonText(new Rect(view.width - 112, y, 110, 34),
                        "RimCoop_DismissMember".Translate()))
                    {
                        var request = order(row.Id, row.Inside, true);
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                            "RimCoop_ConfirmDismiss".Translate(row.Label),
                            () => { if (IsOpen) ContainerOrder.Submit(request, ContainerTransferInput.WindowRow); }, destructive: true));
                    }
                }
                y += 42;
            }
        }
        finally { Widgets.EndScrollView(); }
    }
}

// Only elements already belonging to the resolved holder are addressable.
internal static class ContainerOrder
{
    internal static T? Unique<T>(IEnumerable<T> candidates, int id, Func<T, int> identity) where T : class
    {
        if (id <= 0) return null;
        T? result = null;
        foreach (var item in candidates)
        {
            if (item == null || identity(item) != id) continue;
            if (result != null) return null;
            result = item;
        }
        return result;
    }

    internal static bool Submit(InteractionOrder order, ContainerTransferInput input) =>
        ContainerTransferSubmission.Submit(input, order, nativeManifestHandled: false);

    internal static bool SubmitDirectTarget(InteractionOrder order) => Submit(order, ContainerTransferInput.DirectTarget);
    internal static bool SubmitContextMenu(InteractionOrder order) => Submit(order, ContainerTransferInput.ContextMenu);
    internal static bool SubmitDragDrop(InteractionOrder order) => Submit(order, ContainerTransferInput.DragDrop);

    internal static HostInteractionBus.Outcome Begin<T>(IEnumerable<T> members, int id,
        Func<T, int> identity, Func<T, bool> allowed, Func<T, bool> invoke,
        Func<T, bool> completed, Action refresh) where T : class
    {
        var target = Unique(members, id, identity);
        if (target == null || HostInteractionBus.IsBusy(target) || !allowed(target)) return HostInteractionBus.Outcome.Denied;

        // A live Thing gets a host-owned identity/quantity revision immediately before
        // native invocation. Legacy non-Thing synthetic members retain the registered
        // provider's own identity and permission gate; no synthetic Thing is fabricated.
        ContainerMemberRegistration? quoted = null;
        if (target is Thing thing && ContainerTransferPlan.TryDescribeSource(thing, out _))
        {
            if (!ContainerTransferPlan.TryRegister(thing, thing.stackCount, out var registration) ||
                !ContainerTransferPlan.Matches(thing, registration)) return HostInteractionBus.Outcome.Denied;
            quoted = registration;
        }
        if (quoted is { } expected && target is Thing current && !ContainerTransferPlan.Matches(current, expected))
            return HostInteractionBus.Outcome.Denied;
        if (!invoke(target)) return HostInteractionBus.Outcome.Denied;
        return new(true, () => completed(target), refresh, target);
    }
}
