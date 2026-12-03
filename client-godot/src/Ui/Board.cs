using System.Collections.Generic;
using Godot;

namespace Cribbage.Ui;

// Board draws the cribbage board the way the web client does
// (server/web/static/app.js, Board), in either of its two styles, lying
// along the top of the table:
//   - serpentine: the classic board cut in the shape of its track. Holes
//     1-35 run out along one arm, 37-44 fan round the far end, 46-80 come
//     back along the next, 82-84 turn at the near end, and 86-120 run out
//     along the middle to the single 121 game hole;
//   - long: four runs of 30 holes snaking across a wooden board, the two
//     lanes side by side, each player finishing in their own game hole.
// Both are worked in the web board's drawing units and scaled to fit.
// Each player has a front peg at the score and a back peg at the score
// before it; when a score changes the back peg leapfrogs to the new hole.
public partial class Board : Control
{
    // The tallest the board is drawn, so the felt still fits below it;
    // the table lowers it in a short window.
    float maxHeight = 200;
    public float MaxHeight
    {
        get => maxHeight;
        set
        {
            if (!Mathf.IsEqualApprox(maxHeight, value))
            {
                maxHeight = value;
                Layout();
            }
        }
    }

    readonly bool serpentine;
    readonly Vector2 view;
    readonly float pegR;
    readonly Control top;
    readonly Font font, numFont, nameFont;

    readonly int[] score = new int[2], back = new int[2];
    // Where each player's moving peg is drawn from, and how far through its hop.
    readonly int[] from = new int[2];
    readonly float[] hop = { 1, 1 };
    int mine;
    string game = "";
    string meName = "", oppName = "";

    // The drawing's scale and offset in this control.
    float k = 1;
    Vector2 origin;

    public Board(string style)
    {
        serpentine = style != "long";
        view = serpentine ? new Vector2(1020, 200) : new Vector2(1000, 232);
        pegR = serpentine ? 8.5f : 9;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        font = new SystemFont { FontWeight = 600 };
        // Slanted rather than italic, so it holds where no italic face exists.
        numFont = new FontVariation
        {
            BaseFont = new SystemFont { FontWeight = 700 },
            VariationTransform = new Transform2D(1, 0.2f, 0, 1, 0, 0),
        };
        nameFont = new SystemFont { FontWeight = 800 };
        // Holes, numbers and pegs draw over the track's lines.
        top = new Control { MouseFilter = MouseFilterEnum.Ignore };
        top.Draw += DrawTop;
        Resized += Layout;
    }

    public override void _Ready()
    {
        AddChild(top);
        top.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        Layout();
    }

    // Set shows the pegs, seat `me` in the "me" lane. With animate, a peg
    // that moved hops from its old hole.
    public void Set(string gameId, int me, int[] scores, int[] trail, string myName, string theirName, bool animate)
    {
        var same = gameId == game;
        game = gameId;
        mine = me;
        meName = Label(myName);
        oppName = Label(theirName);
        for (var s = 0; s < 2; s++)
        {
            var moved = same && scores[s] != score[s];
            if (moved && animate)
            {
                from[s] = back[s] == trail[s] ? score[s] : back[s];
                var seat = s;
                hop[s] = 0;
                var tw = CreateTween();
                tw.TweenMethod(Callable.From<float>(t => { hop[seat] = t; top.QueueRedraw(); }), 0f, 1f, .45)
                    .SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
                Sfx.Play("peg");
            }
            else if (!animate || !same)
            {
                hop[s] = 1;
            }
            score[s] = scores[s];
            back[s] = trail[s];
        }
        top.QueueRedraw();
    }

    static string Label(string name)
    {
        var u = name.ToUpperInvariant();
        return u.Length > 7 ? u[..7] : u;
    }

    // Layout sizes the board to its width, up to MaxHeight, and redraws the
    // track at the new scale.
    void Layout()
    {
        var h = Mathf.Min(Size.X * view.Y / view.X, MaxHeight);
        if (!Mathf.IsEqualApprox(CustomMinimumSize.Y, h))
        {
            CustomMinimumSize = new Vector2(0, h);
        }
        var pad = serpentine ? 0 : 6;
        k = Mathf.Max(0.01f, Mathf.Min((Size.X - 2 * pad) / view.X, (Size.Y - 2 * pad) / view.Y));
        origin = (Size - view * k) / 2;
        foreach (var c in GetChildren())
        {
            if (c is Line2D)
            {
                RemoveChild(c);
                c.QueueFree();
            }
        }
        if (serpentine)
        {
            SerpentineLines();
        }
        else
        {
            LongLines();
        }
        if (top.GetParent() == this)
        {
            MoveChild(top, -1);
        }
        QueueRedraw();
        top.QueueRedraw();
    }

    Vector2 At(float x, float y) => origin + new Vector2(x, y) * k;
    Vector2 At(Vector2 p) => origin + p * k;

    Line2D Line(List<Vector2> pts, float width, Color color, Vector2 shift = default)
    {
        var l = new Line2D
        {
            Width = width * k,
            DefaultColor = color,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
        };
        foreach (var p in pts)
        {
            l.AddPoint(At(p) + shift);
        }
        AddChild(l);
        return l;
    }

    // Arc adds the points of a circular arc from angle a0 to a1 (radians,
    // y down) to pts.
    static void Arc(List<Vector2> pts, Vector2 c, float r, float a0, float a1)
    {
        const int n = 24;
        for (var i = 0; i <= n; i++)
        {
            var t = a0 + (a1 - a0) * i / n;
            pts.Add(c + new Vector2(Mathf.Cos(t), Mathf.Sin(t)) * r);
        }
    }

    // ---- Serpentine ------------------------------------------------------
    // The geometry is worked in portrait, start at the bottom left, then
    // turned a quarter clockwise to lie along the top of the table.

    const float P = 18;   // distance between rows of holes
    const float S = 70;   // distance between arms; the far turn's radius
    const float HW = 10;  // half the distance between the two lanes
    const float BW = 23;  // half the board's width
    const float CYT = -6, YB = 44 * P, CYB = YB + 6; // centres of the far and near turns

    static Vector2 Map(float px, float py) => new(910 - py, 100 + px);
    static Vector2 Map(Vector2 p) => Map(p.X, p.Y);

    // Lane 1 runs on the outside of both turns.
    int LaneOf(int seat) => seat == mine ? 0 : 1;

    // SHole gives the portrait position of hole n (1-121, or 0 for the start
    // holes) in lane j; peg picks between the two start holes.
    static Vector2 SHole(int j, int n, int peg)
    {
        var sg = j == 1 ? -1 : 1;
        float a = -S + sg * HW, b = sg * HW, c = S - sg * HW;
        if (n <= 0)
        {
            return new Vector2(a, (peg == 1 ? 45 : 44) * P);
        }
        if (n <= 35)
        {
            return new Vector2(a, (2 + 6 * (6 - (n - 1) / 5) + 4 - (n - 1) % 5) * P);
        }
        if (n == 36)
        {
            return new Vector2(a, 0);
        }
        if (n <= 44)
        {
            float r = S - sg * HW, t = -Mathf.Pi + (n - 36.5f) * Mathf.Pi / 8;
            return new Vector2(r * Mathf.Cos(t), CYT + r * Mathf.Sin(t));
        }
        if (n == 45)
        {
            return new Vector2(c, 0);
        }
        if (n <= 80)
        {
            var i = n - 46;
            return new Vector2(c, (2 + 6 * (i / 5) + i % 5) * P);
        }
        if (n == 81)
        {
            return new Vector2(c, YB);
        }
        if (n <= 84)
        {
            float r = S / 2 - sg * HW, t = (n - 81.5f) * Mathf.Pi / 3;
            return new Vector2(S / 2 + r * Mathf.Cos(t), CYB + r * Mathf.Sin(t));
        }
        if (n == 85)
        {
            return new Vector2(b, YB);
        }
        if (n <= 120)
        {
            var i = n - 86;
            return new Vector2(b, (2 + 6 * (6 - i / 5) + 4 - i % 5) * P);
        }
        return Vector2.Zero;
    }

    // Track traces the board's whole length at offset off from its centre
    // line (0 the centre, ±HW the lanes), ending at portrait y `end`.
    static List<Vector2> Track(float off, float end)
    {
        var pts = new List<Vector2> { new(-S + off, 45 * P) };
        Arc(pts, new Vector2(0, CYT), S - off, -Mathf.Pi, 0);
        Arc(pts, new Vector2(S / 2, CYB), S / 2 - off, 0, Mathf.Pi);
        pts.Add(new Vector2(off, end));
        return pts.ConvertAll(Map);
    }

    void SerpentineLines()
    {
        var p = Style.P;
        var whole = Track(0, 0);
        Line(whole, 53, new Color(0, 0, 0, 0.22f), new Vector2(0, 4 * k));
        Line(whole, 49, p.BoardInk.Lerp(p.WoodDark, 0.55f));
        var wood = Line(whole, 46, Colors.White);
        wood.Material = WoodShader(Map(-BW, 0).Y, Map(BW, 0).Y);
        Line(Track(-HW, 2 * P), 13, p.Theirs with { A = 0.22f });
        Line(Track(HW, 2 * P), 13, p.Mine with { A = 0.22f });
    }

    // WoodShader shades a line from Wood at screen y y0 to WoodDark at y1,
    // as the web board's gradient does.
    ShaderMaterial WoodShader(float y0, float y1)
    {
        var m = new ShaderMaterial
        {
            Shader = new Shader
            {
                Code = """
                    shader_type canvas_item;
                    uniform vec4 a : source_color;
                    uniform vec4 b : source_color;
                    uniform float y0;
                    uniform float y1;
                    varying float y;
                    void vertex() { y = VERTEX.y; }
                    void fragment() { COLOR = mix(a, b, clamp((y - y0) / (y1 - y0), 0.0, 1.0)); }
                    """,
            },
        };
        m.SetShaderParameter("a", Style.P.Wood);
        m.SetShaderParameter("b", Style.P.WoodDark);
        m.SetShaderParameter("y0", At(0, y0).Y);
        m.SetShaderParameter("y1", At(0, y1).Y);
        return m;
    }

    void DrawSerpentine()
    {
        var p = Style.P;
        // Numbers between the groups of five; the skunk lines fall at 60/61
        // and 90/91, where the 60 and 90 sit.
        void Num(float px, float slot, string text)
        {
            var at = Map(px, slot * P);
            var skunk = text is "60" or "90";
            if (skunk)
            {
                top.DrawDashedLine(At(Map(px - BW + 3, slot * P)), At(Map(px + BW - 3, slot * P)), p.Skunk, 3 * k, 4 * k);
            }
            Text(numFont, at + new Vector2(0, 3.5f), text, 10, skunk ? p.Skunk : p.BoardInk, HorizontalAlignment.Center,
                skunk ? p.Wood.Lerp(p.WoodDark, 0.5f) : null);
        }
        Num(-S, 1, "35");
        Num(0, 1, "120");
        Num(S, 1, "45");
        for (var g = 0; g < 6; g++)
        {
            Num(-S, 7 + 6 * g, $"{30 - 5 * g}");
            Num(0, 7 + 6 * g, $"{115 - 5 * g}");
            Num(S, 7 + 6 * g, $"{50 + 5 * g}");
        }
        Num(-S, 43, "Start");
        Num(0, 43, "85");
        Num(S, 43, "80");

        for (var j = 0; j < 2; j++)
        {
            for (var n = 1; n <= 120; n++)
            {
                top.DrawCircle(At(Map(SHole(j, n, 0))), 4.2f * k, p.Hole);
            }
            for (var i = 0; i < 2; i++)
            {
                top.DrawCircle(At(Map(SHole(j, 0, i))), 4.2f * k, p.Hole);
            }
        }
        GameHole(Map(SHole(0, 121, 0)), 6.5f);
        // The names fit beyond the start holes.
        for (var j = 0; j < 2; j++)
        {
            var at = Map(SHole(j, 0, 0).X, 45 * P + BW + 6);
            Text(nameFont, at + new Vector2(0, 3.5f), j == 0 ? meName : oppName, 10, p.BoardInk, HorizontalAlignment.Right);
        }
    }

    // ---- Long track --------------------------------------------------------

    const float X0 = 132, Step = 25, Gap = 11;
    const float LaneGap = 22, Run = 50, Top = 30; // lane spacing, run spacing, first lane

    static float HoleX(int i) => X0 + i * Step + i / 5 * Gap;
    static readonly float XL = X0 - 14, XR = HoleX(29) + 14; // where straight runs meet the turns

    // LaneY is the y of a lane in run r (0-3). Even runs put the opponent
    // above; odd runs swap. Lane 0 is "me".
    static float LaneY(int r, int lane) => Top + r * Run + ((lane == 1) == (r % 2 == 0) ? 0 : LaneGap);

    static Vector2 LHole(int lane, int n, int peg)
    {
        if (n <= 0)
        {
            return new Vector2(peg == 1 ? 98 : 74, LaneY(0, lane));
        }
        if (n >= 121)
        {
            return new Vector2(98, LaneY(3, lane));
        }
        int r = (n - 1) / 30, i = (n - 1) % 30;
        return new Vector2(HoleX(r % 2 == 1 ? 29 - i : i), LaneY(r, lane));
    }

    // LanePath traces a lane's whole track, from the start holes, through
    // the four runs and three turns, to the game hole.
    static List<Vector2> LanePath(int lane)
    {
        var pts = new List<Vector2> { new(60, LaneY(0, lane)), new(XR, LaneY(0, lane)) };
        for (var r = 1; r < 4; r++)
        {
            float y0 = LaneY(r - 1, lane), y1 = LaneY(r, lane);
            var right = r % 2 == 1;
            var x = right ? XR : XL;
            Arc(pts, new Vector2(x, (y0 + y1) / 2), (y1 - y0) / 2, -Mathf.Pi / 2, right ? Mathf.Pi / 2 : -3 * Mathf.Pi / 2);
            pts.Add(new Vector2(r == 3 ? 86 : right ? XL : XR, y1));
        }
        return pts;
    }

    void LongLines()
    {
        var p = Style.P;
        Line(LanePath(1), 20, p.Theirs with { A = 0.28f });
        Line(LanePath(0), 20, p.Mine with { A = 0.28f });
        Line(LanePath(1), 14, p.Groove);
        Line(LanePath(0), 14, p.Groove);
    }

    // DrawLongWood draws the long board's wooden panel: a rounded panel
    // shaded top to bottom, with a faint grain.
    void DrawLongWood()
    {
        var p = Style.P;
        var rect = new Rect2(origin - new Vector2(6, 6), view * k + new Vector2(12, 12));
        var pts = new List<Vector2>();
        const float r = 14;
        void Corner(Vector2 c, float a0) { Arc(pts, c, r, a0, a0 + Mathf.Pi / 2); }
        Corner(rect.Position + new Vector2(rect.Size.X - r, r), -Mathf.Pi / 2);
        Corner(rect.End - new Vector2(r, r), 0);
        Corner(new Vector2(rect.Position.X + r, rect.End.Y - r), Mathf.Pi / 2);
        Corner(rect.Position + new Vector2(r, r), Mathf.Pi);
        var colors = pts.ConvertAll(q => p.Wood.Lerp(p.WoodDark, (q.Y - rect.Position.Y) / rect.Size.Y));
        DrawRect(new Rect2(rect.Position + new Vector2(0, 6), rect.Size), new Color(0, 0, 0, 0.25f));
        DrawPolygon(pts.ToArray(), colors.ToArray());
        for (var x = rect.Position.X + r; x < rect.End.X - r; x += 11)
        {
            DrawLine(new Vector2(x, rect.Position.Y + 2), new Vector2(x - rect.Size.Y * 0.035f, rect.End.Y - 2), p.WoodGrain, 3);
        }
    }

    void DrawLong()
    {
        var p = Style.P;
        var tick = p.Hole.Lerp(p.BoardInk, 0.3f);
        for (var r = 0; r < 4; r++)
        {
            for (var lane = 0; lane < 2; lane++)
            {
                for (var i = 0; i < 30; i++)
                {
                    top.DrawCircle(At(HoleX(i), LaneY(r, lane)), 4.6f * k, i % 5 == 4 ? tick : p.Hole);
                }
            }
        }
        for (var lane = 0; lane < 2; lane++)
        {
            foreach (var x in new[] { 74f, 98f })
            {
                top.DrawCircle(At(x, LaneY(0, lane)), 4.6f * k, p.Hole);
            }
            GameHole(new Vector2(98, LaneY(3, lane)), 7);
            Text(nameFont, new Vector2(12, LaneY(0, lane) + 4), lane == 0 ? meName : oppName, 11, p.BoardInk, HorizontalAlignment.Left);
        }
        Text(font, new Vector2(82, (LaneY(3, 0) + LaneY(3, 1)) / 2 + 4), "121", 11, p.BoardInk, HorizontalAlignment.Right);
        // A player who loses without passing 61 is double-skunked; without
        // passing 91, skunked.
        void Skunk(int r, string label)
        {
            var right = r % 2 == 1;
            var cy = (Top + (r - 1) * Run + Top + r * Run + LaneGap) / 2;
            float x = right ? XR : XL, dir = right ? 1 : -1;
            top.DrawDashedLine(At(x + dir * 6, cy), At(x + dir * 44, cy), p.Skunk, 3 * k, 4 * k);
            Text(nameFont, new Vector2(x + dir * 50, cy + 4), label, 11, p.Skunk, right ? HorizontalAlignment.Left : HorizontalAlignment.Right);
        }
        Skunk(2, "SS");
        Skunk(3, "S");
    }

    // ---- Shared drawing -----------------------------------------------------

    void GameHole(Vector2 at, float r)
    {
        top.DrawCircle(At(at), r * k, Style.P.Hole);
        top.DrawArc(At(at), r * k, 0, Mathf.Tau, 32, Style.P.BoardInk, 1.5f * k, true);
    }

    // Text draws text with its baseline at drawing point at, anchored by
    // align, optionally outlined.
    void Text(Font f, Vector2 at, string text, float size, Color color, HorizontalAlignment align, Color? outline = null)
    {
        var px = Mathf.Max(1, Mathf.RoundToInt(size * k));
        var w = f.GetStringSize(text, HorizontalAlignment.Left, -1, px).X;
        var pos = At(at);
        pos.X -= align switch { HorizontalAlignment.Center => w / 2, HorizontalAlignment.Right => w, _ => 0 };
        if (outline is { } o)
        {
            top.DrawStringOutline(f, pos, text, HorizontalAlignment.Left, -1, px, Mathf.Max(1, Mathf.RoundToInt(4 * k)), o);
        }
        top.DrawString(f, pos, text, HorizontalAlignment.Left, -1, px, color);
    }

    Vector2 Hole(int seat, int n, int peg)
    {
        var lane = LaneOf(seat);
        return serpentine ? Map(SHole(lane, Mathf.Min(n, 121), peg)) : LHole(lane, n, peg);
    }

    public override void _Draw()
    {
        if (!serpentine)
        {
            DrawLongWood();
        }
    }

    void DrawTop()
    {
        if (serpentine)
        {
            DrawSerpentine();
        }
        else
        {
            DrawLong();
        }
        for (var s = 0; s < 2; s++)
        {
            var c = s == mine ? Style.P.Mine : Style.P.Theirs;
            // At the start both pegs sit in the two start holes.
            var backPeg = back[s] != score[s] || score[s] <= 0;
            if (backPeg)
            {
                Peg(At(Hole(s, back[s], 0)), c, back[s] == score[s] ? 1 : Trail);
            }
            if (hop[s] < 1)
            {
                // The peg that was behind jumps over the other one.
                var a = At(Hole(s, from[s], 1));
                var b = At(Hole(s, score[s], 1));
                Peg(a.Lerp(b, hop[s]) + new Vector2(0, -26 * k * Mathf.Sin(hop[s] * Mathf.Pi)), c);
                continue;
            }
            Peg(At(Hole(s, score[s], 1)), c);
        }
    }

    // The trailing peg is drawn smaller rather than darker, so it stays as
    // easy to find as the front one.
    const float Trail = .74f;

    // Peg draws a peg in the seat's colour inside a light ring and a dark
    // edge of fixed screen widths, which set it off from its lane in every
    // theme and at any scale.
    void Peg(Vector2 at, Color c, float scale = 1)
    {
        var p = Style.P;
        var r = pegR * k * scale;
        if (p.Name == "midnight")
        {
            top.DrawCircle(at, r + 4, c with { A = 0.25f });
        }
        top.DrawCircle(at, r + 1.3f * k * scale + 0.75f, p.PegEdge);
        top.DrawCircle(at, r + 1.1f, p.PegRing);
        top.DrawCircle(at, Mathf.Max(1, r - 1.1f), c);
        top.DrawCircle(at + new Vector2(-r / 3, -r / 3), r * 0.29f, new Color(1, 1, 1, 0.55f));
    }
}
