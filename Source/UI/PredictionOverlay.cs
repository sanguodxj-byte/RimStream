using RimCoop.Commands;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

public static class PredictionOverlay
{
    /// <summary>Paint only: the ledger and this overlay never mutate map collections or game state.</summary>
    public static void DrawActiveOnGUI(IReadOnlyList<PredictionView> predictions)
    {
        if (Current.ProgramState != ProgramState.Playing || Event.current?.type != EventType.Repaint || predictions.Count == 0) return;
        var oldColor = GUI.color;
        int oldDepth = GUI.depth;
        try
        {
            GUI.depth = 0;
            for (int p = 0; p < predictions.Count; p++)
            {
                var prediction = predictions[p];
                GUI.color = prediction.Phase == PredictionPhase.AwaitingDecision
                    ? new Color(1f, 0.88f, 0.3f, 0.9f)
                    : new Color(0.45f, 0.9f, 1f, 0.9f);
                for (int i = 0; i < prediction.Cells.Count; i++)
                {
                    var cell = prediction.Cells[i];
                    Vector2 ui = GUI.skin.label.CalcSize(new GUIContent(prediction.DisplayText));
                    Rect? firstRect = null;
                    if (i < 256)
                    {
                        Vector2 start = Verse.UI.MapToUIPosition(new Vector3(cell.X - 0.5f, 0f, cell.Z - 0.5f));
                        Vector2 end = Verse.UI.MapToUIPosition(new Vector3(cell.X + 0.5f, 0f, cell.Z + 0.5f));
                        var rect = Rect.MinMaxRect(Mathf.Min(start.x, end.x), Mathf.Min(start.y, end.y),
                            Mathf.Max(start.x, end.x), Mathf.Max(start.y, end.y));
                        if (rect.width > 0 && rect.height > 0)
                        {
                            GUI.Box(rect, GUIContent.none);
                            firstRect = rect;
                        }
                    }
                    if (i == 0)
                    {
                        Vector2 point = new Vector3(cell.X, 0, cell.Z).MapToUIPosition();
                        var label = firstRect ?? new Rect(point.x - 72, point.y - 24, 144, 22);
                        var textRect = new Rect(label.xMax + 4, label.y, Math.Max(100, ui.x + 8), 22);
                        GUI.Label(textRect, prediction.DisplayText);
                    }
                }
            }
        }
        finally
        {
            GUI.color = oldColor;
            GUI.depth = oldDepth;
        }
    }
}
