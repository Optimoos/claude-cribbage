using System.Collections.Generic;
using System.Linq;
using Cribbage.Protocol;

namespace Cribbage;

// GameState is what the client knows about one game. Update is the latest
// update from the server; the table shows V, which replays each update's
// events one at a time and then settles on the server's observation.
public sealed class GameState
{
    public sealed record Line(string Text, int Points, bool Mine, bool Neutral);

    public GameSummary Game;
    public GameUpdate? Update; // the latest update with an observation
    public readonly List<Line> Log = new();
    public View V = new();

    public GameState(GameSummary g)
    {
        Game = g;
        V.Reset(g);
    }

    public Observation? Obs => Update?.Observation;
    public int Me => Game.Seat < 0 ? 0 : Game.Seat;
    public bool Finished => Game.Status == GameStatus.Finished;

    // Received records u as the latest state; the view catches up as it
    // replays.
    public void Received(GameUpdate u)
    {
        Game = u.Game;
        if (u.Observation != null)
        {
            Update = u;
        }
    }

    // Restart makes the view the server's state with nothing to replay,
    // as after a reconnect.
    public void Restart(GameUpdate u)
    {
        V = new View();
        V.Reset(u.Game);
        V.Sync(u);
        if (u.History.Count > 0)
        {
            Log.Clear();
            foreach (var e in u.History)
            {
                LogEvent(u.Game, e);
            }
        }
    }

    void LogEvent(GameSummary g, Event e)
    {
        var neutral = e.Kind is EventKind.Deal or EventKind.CountReset or EventKind.CutForDeal;
        Log.Add(new Line(Text.Describe(g, e), e.Points, e.Seat == Me, neutral));
    }

    // Apply replays one event onto the view, logs it, and returns what to
    // show for it.
    // With hindsight on, showing my hand also logs the best keep.
    public Fx Apply(Event e, GameUpdate u, bool hindsight)
    {
        var g = u.Game;
        var v = V;
        var me = Me;
        var mine = e.Seat == me;
        var fx = new Fx();
        LogEvent(g, e);
        if (e.Scores.Count == 2)
        {
            for (var s = 0; s < 2; s++)
            {
                if (e.Scores[s] != v.Scores[s])
                {
                    fx.Scored.Add((s, e.Scores[s] - v.Scores[s]));
                    v.Trail[s] = v.Scores[s];
                    v.Scores[s] = e.Scores[s];
                }
            }
        }
        switch (e.Kind)
        {
            case EventKind.CutForDeal:
                fx.Ms = 1300;
                fx.Note = $"Cut: {Text.Card(e.Cards[me == 1 ? 1 : 0])} vs {Text.Card(e.Cards[me == 1 ? 0 : 1])}";
                fx.At = "deck";
                break;
            case EventKind.Deal:
                v.Dealer = e.Seat;
                v.Phase = Phase.Discard;
                v.Showing = false;
                v.Played.Clear();
                v.SeqStart = v.Count = 0;
                v.Starter = null;
                v.Discarded = v.OppDiscarded = false;
                v.MyDiscards.Clear();
                v.OppReveal = v.CribOpen = null;
                v.Hand = DealtHand(u);
                v.OppHandSize = 6;
                v.Legal.Clear();
                v.MustAct = false;
                v.Fresh.UnionWith(v.Hand);
                v.FreshOpp = true;
                fx.Sound = "deal";
                fx.Ms = 1000;
                break;
            case EventKind.Discard:
                if (mine)
                {
                    var d = u.Observation?.Discards.ToList() ?? new List<uint>();
                    v.Hand.RemoveAll(d.Contains);
                    v.MyDiscards = d;
                    v.Discarded = true;
                }
                else
                {
                    v.OppDiscarded = true;
                    v.OppHandSize = System.Math.Max(0, v.OppHandSize - 2);
                }
                v.FreshCrib = true;
                fx.Sound = "card";
                fx.Ms = mine ? 300 : 650;
                break;
            case EventKind.Starter:
                v.Starter = e.Card;
                v.Phase = Phase.Pegging;
                v.Shows.Clear();
                v.FreshStarter = true;
                fx.Sound = "card";
                fx.Ms = 1100;
                if (e.Points > 0)
                {
                    fx.Label = "his heels";
                    fx.At = "deck";
                    fx.Ms = 1600;
                }
                break;
            case EventKind.Play:
                v.Played.Add(new PlayedCard { Card = e.Card, Seat = e.Seat });
                v.Count = e.Count;
                if (mine)
                {
                    v.Hand.Remove(e.Card);
                }
                else
                {
                    v.OppHandSize = System.Math.Max(0, v.OppHandSize - 1);
                }
                v.Fresh.Add(e.Card);
                v.Hot = e.Count is 15 or 31;
                fx.Sound = "card";
                fx.Ms = mine ? 500 : 950;
                if (e.Points > 0)
                {
                    fx.Label = Text.PegDetail(e.Peg);
                    fx.At = "play";
                    fx.Ms += 600;
                }
                break;
            case EventKind.Go:
                fx.Note = $"{(mine ? "You" : "They")} say “Go”";
                fx.At = "play";
                fx.Sound = "go";
                fx.Ms = 900;
                break;
            case EventKind.GoPoint:
                fx.Label = "for the go";
                fx.At = "play";
                fx.Ms = 900;
                break;
            case EventKind.LastCard:
                fx.Label = "last card";
                fx.At = "play";
                fx.Ms = 900;
                break;
            case EventKind.CountReset:
                v.SeqStart = v.Played.Count;
                v.Count = 0;
                fx.Ms = 550;
                break;
            case EventKind.ShowHand:
            case EventKind.ShowCrib:
                var crib = e.Kind == EventKind.ShowCrib;
                if (!v.Showing)
                {
                    v.Showing = true;
                    v.Shows.Clear();
                }
                v.Shows.Add(e);
                v.FreshShows.Add(e);
                if (!crib && mine && hindsight && v.MyDiscards.Count == 2)
                {
                    var (cards, points) = Hindsight.BestKeep(e.Cards.Concat(v.MyDiscards).ToList(), e.Card, e.Cards.ToList());
                    if (points > e.Points)
                    {
                        v.Best = (e, cards, points, v.MyDiscards.ToList());
                    }
                    Log.Add(new Line(points > e.Points
                        ? $"Hindsight: keeping {string.Join(" ", cards.Select(Text.Card))} would have scored {points} (you scored {e.Points})"
                        : $"Hindsight: your keep was the best possible ({e.Points})", 0, true, false));
                }
                if (crib)
                {
                    v.CribOpen = e.Cards.ToList();
                }
                else if (!mine)
                {
                    v.OppReveal = e.Cards.ToList();
                }
                fx.Label = crib ? "crib" : "hand";
                fx.Ms = 330;
                break;
            case EventKind.GameOver:
                v.Over = (e.Seat, false);
                v.OverFresh = true;
                fx.Ms = 0;
                break;
            case EventKind.Resign:
                v.Over = (1 - e.Seat, true);
                v.OverFresh = true;
                fx.Ms = 0;
                break;
        }
        return fx;
    }

    static List<uint> DealtHand(GameUpdate u)
    {
        var o = u.Observation;
        if (o == null)
        {
            return new List<uint>();
        }
        return o.Discarded ? o.Kept.Concat(o.Discards).ToList() : o.Hand.ToList();
    }
}

// Fx is what to show for one replayed event, and how long to pause after.
public sealed class Fx
{
    public int Ms = 600;
    public readonly List<(int Seat, int Points)> Scored = new();
    public string Label = "";
    public string At = "plate"; // where points float up: plate, deck or play
    public string? Sound;
    public string? Note;
}

// View is the table as currently shown.
public sealed class View
{
    public GameSummary Game = new();
    public Phase Phase;
    public bool Showing; // replaying the show
    public int HandNumber, Dealer = -1;
    public List<uint> Hand = new();
    public int OppHandSize;
    public bool Discarded, OppDiscarded;
    public List<uint> MyDiscards = new();
    public uint? Starter;
    public readonly List<PlayedCard> Played = new();
    public int SeqStart, Count;
    public readonly List<Event> Shows = new();
    public (Event Show, List<uint> Cards, int Points, List<uint> Discards)? Best; // a better keep for my shown hand, and what I threw
    public List<uint>? OppReveal, CribOpen;
    public readonly int[] Scores = new int[2], Trail = new int[2];
    public bool MustAct, Busy;
    public readonly List<Action> Legal = new();
    public (int Winner, bool Resigned)? Over;
    public bool OverFresh, BannerClosed;

    // One-shot animation hints, cleared after each render.
    public readonly HashSet<uint> Fresh = new();
    public readonly HashSet<Event> FreshShows = new();
    public bool FreshOpp, FreshStarter, FreshCrib, Hot;

    public void Reset(GameSummary g)
    {
        Game = g;
        if (g.Scores.Count == 2)
        {
            for (var s = 0; s < 2; s++)
            {
                Scores[s] = Trail[s] = g.Scores[s];
            }
        }
    }

    public void ClearHints()
    {
        Fresh.Clear();
        FreshShows.Clear();
        FreshOpp = FreshStarter = FreshCrib = Hot = false;
    }

    // Sync makes the view agree with the server's observation.
    public void Sync(GameUpdate u)
    {
        var g = u.Game;
        var o = u.Observation;
        Game = g;
        var scores = o != null ? o.Scores : g.Scores;
        if (scores.Count == 2)
        {
            for (var s = 0; s < 2; s++)
            {
                if (scores[s] != Scores[s])
                {
                    Trail[s] = Scores[s];
                    Scores[s] = scores[s];
                }
            }
        }
        if (g.Status == GameStatus.Finished && Over == null && g.Winner >= 0)
        {
            Over = (g.Winner, g.Resigned);
        }
        Legal.Clear();
        Legal.AddRange(u.Legal);
        if (o == null)
        {
            Phase = Phase.Unspecified;
            MustAct = false;
            return;
        }
        if (o.Phase == Phase.Pegging)
        {
            Shows.Clear();
        }
        if (o.Phase != Phase.GameOver)
        {
            OppReveal = CribOpen = null;
        }
        Showing = false;
        Phase = o.Phase;
        HandNumber = o.HandNumber;
        Dealer = o.Dealer;
        Hand = o.Hand.ToList();
        OppHandSize = o.OppHandSize;
        Discarded = o.Discarded;
        OppDiscarded = o.OppDiscarded;
        MyDiscards = o.Discards.ToList();
        Starter = o.HasStarter ? o.Starter : null;
        Played.Clear();
        Played.AddRange(o.Played);
        SeqStart = o.SeqStart;
        Count = o.Count;
        MustAct = o.MustAct;
    }
}

// Hindsight finds which four of my six cards would have scored most with
// the starter.
public static class Hindsight
{
    // Score totals a four-card hand with the starter, as engine.ScoreHand
    // does for a hand (not a crib).
    public static int Score(IList<uint> hand, uint starter)
    {
        var ways = new int[16];
        var cnt = new int[15];
        ways[0] = 1;
        foreach (var c in hand.Append(starter))
        {
            var v = (int)System.Math.Min(c % 13 + 1, 10);
            for (var s = 15; s >= v; s--)
            {
                ways[s] += ways[s - v];
            }
            cnt[c % 13 + 1]++;
        }
        var pts = 2 * ways[15];
        for (var r = 1; r <= 13;)
        {
            if (cnt[r] == 0)
            {
                r++;
                continue;
            }
            int start = r, mult = 1;
            for (; cnt[r] > 0; r++)
            {
                pts += cnt[r] * (cnt[r] - 1);
                mult *= cnt[r];
            }
            if (r - start >= 3)
            {
                pts += (r - start) * mult;
            }
        }
        var suit = hand[0] / 13;
        if (hand.All(c => c / 13 == suit))
        {
            pts += starter / 13 == suit ? 5 : 4;
        }
        if (hand.Any(c => c % 13 == 10 && c / 13 == starter / 13))
        {
            pts++;
        }
        return pts;
    }

    // BestKeep returns the best four of six with the starter, preferring
    // kept on a tie.
    public static (List<uint> Cards, int Points) BestKeep(List<uint> six, uint starter, List<uint> kept)
    {
        var best = (kept, Score(kept, starter));
        for (var i = 0; i < 6; i++)
        {
            for (var j = i + 1; j < 6; j++)
            {
                var cards = six.Where((_, k) => k != i && k != j).ToList();
                var points = Score(cards, starter);
                if (points > best.Item2)
                {
                    best = (cards, points);
                }
            }
        }
        return best;
    }
}
