using Godot;

namespace Cribbage.Ui;

// Spinner is a turning arc that says "working on it".
public partial class Spinner : Control
{
    float angle;

    public Spinner()
    {
        CustomMinimumSize = new Vector2(22, 22);
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public override void _Process(double delta)
    {
        if (IsVisibleInTree())
        {
            angle = (angle + (float)delta * 5) % Mathf.Tau;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        var r = Mathf.Min(Size.X, Size.Y) / 2 - 2;
        DrawArc(Size / 2, r, 0, Mathf.Tau, 32, Style.P.Line, 3, true);
        DrawArc(Size / 2, r, angle, angle + 1.8f, 16, Style.P.Accent, 3, true);
    }
}
