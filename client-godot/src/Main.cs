using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Cribbage.Net;
using Cribbage.Protocol;
using Cribbage.Ui;
using Godot;

namespace Cribbage;

// Main is the whole client: it owns the connection and the games, and shows
// the login form, or the lobby beside the selected game's table.
public partial class Main : Control
{
    Options opts = new();
    Settings settings = null!;
    Connection? conn;
    AuthOk? me;

    readonly Dictionary<string, GameState> games = new();
    List<GameSummary> openGames = new(), recentGames = new();
    string? selected;
    readonly HashSet<uint> picked = new();
    bool awaiting; // an action was sent and its update has not come back
    // The bots the server offers in the lobby, hardest first, from /api/lobby.
    List<LobbyBot> bots = new();
    string statusText = "";
    bool loginShown;
    // The server's message when it refused this client's protocol version;
    // the connection stays closed until the server changes.
    string upgradeMessage = "";
    const string DefaultReportUrl = "https://github.com/Optimoos/claude-cribbage/issues";
    string reportUrl = DefaultReportUrl;

    // Everything below is rebuilt when the theme changes.
    Control ui = null!;

    // Login
    Control loginView = null!;
    LineEdit serverEdit = null!, userEdit = null!;
    Button serverUnlock = null!;
    Label loginError = null!;
    bool shownOnce;

    // Lobby
    Control lobbyView = null!;
    Label status = null!, who = null!, notice = null!;
    VBoxContainer botPicks = null!, myList = null!, openList = null!, recentList = null!, inviteList = null!;
    Label invitesHeading = null!;
    LineEdit inviteUser = null!, codeEdit = null!;
    List<Invite> invites = new();
    Button muteButton = null!;

    // Table
    Control tableView = null!, emptyView = null!, fxLayer = null!;
    Label oppName = null!, oppScore = null!, meName = null!, meScore = null!, prompt = null!, cribLabel = null!,
        countLabel = null!, phaseLabel = null!;
    HBoxContainer oppHand = null!, cribCards = null!, sequence = null!, earlier = null!, myHand = null!, starterSlot = null!;
    HFlowContainer shows = null!;
    Board board = null!;
    Button discardButton = null!, resignButton = null!;
    RichTextLabel log = null!;
    Control tableArea = null!, scrim = null!, logPanel = null!;
    Button menuButton = null!, logButton = null!;
    bool lobbyOpen, logOpen = true, wasWide = true, showingNow, snap;
    Drawer lobbySlide = null!, logSlide = null!, scrimFade = null!;
    Button lobbyClose = null!;
    StyleBoxFlat lobbyDockBox = null!, lobbyFloatBox = null!, logFloatBox = null!;
    Control scrimHint = null!, loadingView = null!;
    Label loadingLabel = null!;
    Drawer loadingFade = null!, tableFade = null!;
    Tween? areaTween;
    float areaLeft = float.NaN, areaRight = float.NaN;
    bool listed; // the game list has come since this connection signed in
    Control cribCol = null!, deckCol = null!;
    string? logGame;
    int logShown;
    Control bannerLayer = null!;
    string? bannerFor;

    public override void _Ready()
    {
        opts = Options.Parse(OS.GetCmdlineUserArgs());
        settings = new Settings(opts.Profile);
        settings.Server = ServerUrl(opts.Server ?? settings.Server); // fixes a saved https:// address too
        if (opts.Theme != null)
        {
            settings.Theme = opts.Theme;
        }
        if (opts.Board != null)
        {
            settings.Board = opts.Board;
        }
        Style.Use(settings.Theme);
        Sfx.Init(this);
        UpdateSound();
        GetWindow().Title = "Cribbage";
        GetWindow().MinSize = (Vector2I)(new Vector2(660, 640) * DisplayServer.ScreenGetScale());
        GetWindow().SizeChanged += Rescale;
        Rescale();
        BuildUi();
        ShowLogin(false);
        Connect();
        // A saved server that never answers would leave only a blank window:
        // show the sign-in page, with its Server field, after a few seconds.
        GetTree().CreateTimer(5).Timeout += () =>
        {
            if (me == null && conn is not { IsOpen: true })
            {
                ShowLogin(true);
            }
        };
        if (opts.Screenshot != "")
        {
            GetTree().CreateTimer(opts.After).Timeout += SaveScreenshot;
        }
    }

    // Run the finalizers of dropped Godot wrappers (style boxes, tweens,
    // input events) while the engine is still up. Left for shutdown, the
    // .NET finalizer thread races Godot's C# teardown and aborts it
    // ("script_bindings.is_empty()", "Leaked unsafe reference").
    public override void _ExitTree()
    {
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
    }

    public override void _Process(double delta)
    {
        conn?.Poll();
        PollWaiters();
        LoginTick();
        if (opts.Autoplay)
        {
            AutoplayTick();
        }
    }

    // Rapid applies updates at once; autoplay plays rapidly unless asked
    // to animate.
    bool Rapid => settings.Rapid || opts.Autoplay && !opts.Animate;

    void UpdateSound() => Sfx.Enabled = !settings.Muted && !Rapid;

    // ---------------------------------------------------------------
    // Connection

    void Connect()
    {
        conn?.Close();
        upgradeMessage = "";
        reportUrl = DefaultReportUrl;
        var url = settings.Server;
        if (!SafeServer(url))
        {
            // Over plain ws:// anyone on the network path could swap the
            // WebRTC answer and read the session token off the data channel.
            conn = null;
            SetStatus("use wss:// for a server on the internet");
            ShowLogin(me == null); // where the Server field is
            return;
        }
        SetStatus("connecting…");
        Fetch(HttpBase(url) + "/api/config", body =>
        {
            var ice = new List<string>();
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("reportUrl", out var r) && r.ValueKind == JsonValueKind.String &&
                    IsHttps(r.GetString()) && url == settings.Server)
                {
                    reportUrl = r.GetString()!;
                }
                foreach (var s in doc.RootElement.GetProperty("iceServers").EnumerateArray())
                {
                    foreach (var u in s.GetProperty("urls").EnumerateArray())
                    {
                        ice.Add(u.GetString() ?? "");
                    }
                }
            }
            catch (JsonException) { }
            catch (KeyNotFoundException) { }
            catch (System.InvalidOperationException) { }
            if (url != settings.Server)
            {
                return; // changed while fetching
            }
            if (body == "")
            {
                // Keep trying anyway: the network may just not be up yet.
                SetStatus($"can't reach {HttpBase(url)}");
            }
            conn = new Connection(url, ice);
            conn.Opened += OnOpen;
            conn.Closed += () =>
            {
                SetStatus("reconnecting…");
                FailReplies();
            };
            conn.Received += OnMessage;
            conn.Connect();
        });
    }

    // SafeServer reports whether url is encrypted (wss://), or plain ws://
    // to this machine or the local network, where a test server may run.
    static bool SafeServer(string url)
    {
        if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var u))
        {
            return false;
        }
        if (u.Scheme == "wss")
        {
            return true;
        }
        if (u.Scheme != "ws")
        {
            return false;
        }
        if (u.IsLoopback || u.Host == "localhost" || u.Host.EndsWith(".local"))
        {
            return true;
        }
        if (!System.Net.IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip))
        {
            return false;
        }
        if (ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal)
        {
            return true;
        }
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && (b[1] & 0xf0) == 16) || (b[0] == 192 && b[1] == 168));
    }

    // ServerUrl turns what a player types into a signaling URL: a bare
    // host[:port] or an https:// address becomes wss://host[:port]/rtc, and
    // http:// becomes ws:// (wss and https share port 443, so no port is added).
    static string ServerUrl(string s)
    {
        s = s.Trim();
        if (!s.Contains("://"))
        {
            s = "wss://" + s;
        }
        else if (s.StartsWith("https://", System.StringComparison.OrdinalIgnoreCase))
        {
            s = "wss://" + s[8..];
        }
        else if (s.StartsWith("http://", System.StringComparison.OrdinalIgnoreCase))
        {
            s = "ws://" + s[7..];
        }
        if (!System.Uri.TryCreate(s, System.UriKind.Absolute, out var u) || u.Scheme is not ("ws" or "wss"))
        {
            return s;
        }
        return u.AbsolutePath == "/" ? $"{u.Scheme}://{u.Authority}/rtc" : s;
    }

    static bool IsHttps(string? url) =>
        System.Uri.TryCreate(url, System.UriKind.Absolute, out var u) && u.Scheme == "https";

    // IsWebUrl: a link safe to hand to the OS, which would open a file or
    // network path just as readily. http is allowed for a server on this machine.
    static bool IsWebUrl(string? url) =>
        System.Uri.TryCreate(url, System.UriKind.Absolute, out var u) && u.Scheme is "https" or "http";

    // OpenReport opens the server's "Report a bug" page in the browser.
    void OpenReport() => OS.ShellOpen(IsHttps(reportUrl) ? reportUrl : DefaultReportUrl);

    // OpenPrivacy opens the server's privacy page in the browser, if the
    // server is one this client would connect to.
    void OpenPrivacy()
    {
        var url = HttpBase(settings.Server) + "/privacy.html";
        if (SafeServer(settings.Server)) // https, or http to this machine or the LAN
        {
            OS.ShellOpen(url);
        }
        else if (loginShown)
        {
            LoginMessage("Set a secure (wss://) server to see its privacy page.");
        }
        else
        {
            Notice("Set a secure (wss://) server to see its privacy page.");
        }
    }

    // Links makes the "Report a bug · Privacy" row; before runs first (to
    // close a popup, say).
    Control Links(System.Action? before = null)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        LinkButton Link(string text, System.Action open)
        {
            var l = new LinkButton { Text = text, Underline = LinkButton.UnderlineMode.OnHover };
            l.AddThemeColorOverride("font_color", Style.P.Accent);
            l.Pressed += () => { before?.Invoke(); open(); };
            row.AddChild(l);
            return l;
        }
        Link("Report a bug", OpenReport);
        row.AddChild(Style.Label("·", 14, Style.P.Muted));
        Link("Privacy", OpenPrivacy);
        row.AddChild(Style.Label("·", 14, Style.P.Muted));
        Link("Updates", () => OS.ShellOpen(BuildInfo.ReleasesUrl)).TooltipText = $"This is version {BuildInfo.Version}. Open the downloads page.";
        return row;
    }

    static string HttpBase(string ws)
    {
        var u = ws.StartsWith("wss:") ? "https:" + ws[4..] : ws.StartsWith("ws:") ? "http:" + ws[3..] : ws;
        var slash = u.LastIndexOf('/');
        return slash > "https://".Length ? u[..slash] : u;
    }

    // Fetch GETs url and passes the body (empty on failure) to done.
    void Fetch(string url, System.Action<string> done)
    {
        var req = new HttpRequest { Timeout = 4 };
        AddChild(req);
        req.RequestCompleted += (result, code, headers, body) =>
        {
            req.QueueFree();
            done(result == (long)HttpRequest.Result.Success && code == 200 ? System.Text.Encoding.UTF8.GetString(body) : "");
        };
        if (req.Request(url) != Godot.Error.Ok)
        {
            req.QueueFree();
            done("");
        }
    }

    record LobbyBot(string Name, string Label, string Blurb);

    // FetchBots asks the server which bots to offer and how to label them,
    // so the lobby follows the server rather than this build.
    void FetchBots()
    {
        var url = settings.Server;
        Fetch(HttpBase(url) + "/api/lobby", body =>
        {
            if (body == "" || url != settings.Server)
            {
                return;
            }
            try
            {
                using var doc = JsonDocument.Parse(body);
                var info = new Dictionary<string, LobbyBot>();
                foreach (var b in doc.RootElement.GetProperty("bots").EnumerateArray())
                {
                    var name = b.GetProperty("name").GetString() ?? "";
                    var label = b.GetProperty("label").GetString() ?? name;
                    var blurb = b.TryGetProperty("blurb", out var bl) ? bl.GetString() ?? "" : "";
                    info[name] = new LobbyBot(name, label, blurb);
                }
                var offer = new List<LobbyBot>();
                foreach (var n in doc.RootElement.GetProperty("offer").EnumerateArray())
                {
                    if (info.TryGetValue(n.GetString() ?? "", out var b))
                    {
                        offer.Add(b);
                    }
                }
                bots = offer;
                Text.BotLabels = info.ToDictionary(kv => kv.Key, kv => kv.Value.Label);
            }
            catch (System.Exception e) when (e is JsonException or System.InvalidOperationException or KeyNotFoundException)
            {
                return;
            }
            RenderBotPicks();
            RenderAll();
        });
    }

    void OnOpen()
    {
        SetStatus("online");
        LockServer(true);
        FetchBots(); // afresh on every connection: the server may have restarted with other bots
        me = null; // each connection authenticates afresh
        listed = false;
        var token = settings.Token;
        if (token != "")
        {
            Send(new ClientMessage { Resume = new Resume { Token = token } });
        }
        else
        {
            ShowLogin(true);
            ResumeLogin();
        }
    }

    uint Send(ClientMessage m) => conn?.Send(m) ?? 0;

    void OnMessage(ServerMessage m)
    {
        if (m.Error is { Code: ErrorCode.UpgradeRequired } up)
        {
            OnUpgradeRequired(up.Message);
            return;
        }
        if (TakeReply(m))
        {
            return;
        }
        switch (m.BodyCase)
        {
            case ServerMessage.BodyOneofCase.AuthOk:
                me = m.AuthOk;
                deleting = false;
                account = me.Account ?? new Account();
                settings.Token = me.Token;
                settings.LastUser = me.Username;
                loginError.Text = "";
                ResetLogin();
                ShowLogin(false);
                Send(new ClientMessage { ListGames = new ListGames() });
                RenderAll();
                if (opts.Show == "history")
                {
                    ShowHistory();
                }
                else if (opts.Show == "account" && accountWindow == null)
                {
                    ShowAccount();
                }
                else if (opts.Show == "settings")
                {
                    ShowSettings();
                }
                break;
            case ServerMessage.BodyOneofCase.Account:
                account = m.Account;
                RefreshAccount();
                break;
            case ServerMessage.BodyOneofCase.History:
                OnHistory(m.History);
                break;
            case ServerMessage.BodyOneofCase.Error:
                OnError(m.Error);
                break;
            case ServerMessage.BodyOneofCase.GameUpdate:
                OnUpdate(m.GameUpdate);
                break;
            case ServerMessage.BodyOneofCase.Invites:
                SetInvites(m.Invites.Invites_, true);
                break;
            case ServerMessage.BodyOneofCase.GameList:
                listed = true;
                UpdateLoading();
                SetInvites(m.GameList.Invites, false);
                foreach (var g in m.GameList.Mine)
                {
                    if (!games.TryGetValue(g.GameId, out var gs))
                    {
                        games[g.GameId] = new GameState(g);
                    }
                    else if (gs.Update == null)
                    {
                        gs.Game = g;
                        gs.V.Reset(g); // nothing to replay yet: the table shows the list's view
                    }
                }
                openGames = m.GameList.Open.ToList();
                recentGames = m.GameList.Recent.ToList();
                // A game that ended while we were away comes only in Recent.
                var ended = false;
                foreach (var g in recentGames)
                {
                    if (games.TryGetValue(g.GameId, out var old) && !old.Finished)
                    {
                        old.Game = old.V.Game = g;
                        if (old.V.Over == null && g.Winner >= 0)
                        {
                            old.V.Over = (g.Winner, g.Resigned);
                        }
                        ended = true;
                    }
                }
                RenderLobby();
                if (ended)
                {
                    RenderTable();
                }
                break;
            case ServerMessage.BodyOneofCase.MatchQueued:
                Notice("Waiting for an opponent…");
                break;
            case ServerMessage.BodyOneofCase.AccountDeleted:
                AccountDeleted();
                break;
            case ServerMessage.BodyOneofCase.DeviceApproved:
                OnDeviceApproved();
                break;
        }
        AutoplayMessage(m);
    }

    // OnUpgradeRequired stops reconnecting to a server that refuses this
    // client's protocol version: only an update (or another server) helps.
    void OnUpgradeRequired(string message)
    {
        upgradeMessage = (message != "" ? message : "This version of Cribbage is out of date. Please update it to keep playing.")
            + " Choose Updates below to download the new version.";
        conn?.Close();
        me = null;
        CloseAccountWindows();
        SetStatus("out of date");
        Notice(upgradeMessage);
        LoginMessage(upgradeMessage);
        ShowLogin(true);
        RenderAll();
    }

    void OnError(Protocol.Error e)
    {
        if (me == null)
        {
            if (e.Code is ErrorCode.InvalidCredentials or ErrorCode.Unauthenticated && settings.Token != "")
            {
                if (deleting)
                {
                    AccountDeleted(); // the reply was lost as the server closed
                    return;
                }
                settings.Token = ""; // stale session; sign in again
                games.Clear(); // whoever signs in next may be someone else
                invites.Clear();
                selected = null;
                CloseAccountWindows();
                ShowLogin(true);
                return;
            }
            LoginMessage(e.Message);
            ShowLogin(true);
            return;
        }
        awaiting = false;
        Notice(e.Message);
        if (selected != null && games.TryGetValue(selected, out var gs) && gs.Update != null && !gs.V.Busy)
        {
            gs.V.Sync(gs.Update); // undo the optimistic lock on the hand
        }
        RenderTable();
    }

    void OnUpdate(GameUpdate u)
    {
        var id = u.Game.GameId;
        var known = games.TryGetValue(id, out var gs) && gs.Update != null;
        if (gs == null)
        {
            gs = games[id] = new GameState(u.Game);
        }
        gs.Received(u);
        if (id == selected)
        {
            awaiting = false;
        }
        if (gs.Finished)
        {
            if (id != selected)
            {
                Notice(Text.GameOver(u.Game));
            }
            Send(new ClientMessage { ListGames = new ListGames() });
        }
        if (selected == null || (!known && !gs.Finished && !u.Full))
        {
            Select(id);
        }
        if (u.Game.Status == GameStatus.Active && notice.Text.StartsWith("Waiting for an opponent"))
        {
            notice.Text = "";
        }
        UpdateTitle();
        RenderLobby();
        Enqueue(u);
    }

    void Select(string id)
    {
        if (selected != id)
        {
            SkipAnimation();
            picked.Clear();
            awaiting = false;
        }
        selected = id;
        lobbyOpen = false;
        if (games.TryGetValue(id, out var gs) && gs.Update == null)
        {
            Send(new ClientMessage { SyncGame = new SyncGame { GameId = id } });
        }
        RenderLobby();
        RenderTable();
    }

    void Act(Action a)
    {
        if (selected == null)
        {
            return;
        }
        Send(new ClientMessage { Act = new Act { GameId = selected, Action = a } });
        EndTails();
        picked.Clear();
        awaiting = true;
        var v = games[selected].V;
        v.Legal.Clear();
        v.MustAct = false;
        RenderTable();
    }

    void CreateGame(string bot) => Send(new ClientMessage { CreateGame = new CreateGame { Bot = bot } });

    // ---------------------------------------------------------------
    // Layout

    void BuildUi()
    {
        Theme = Style.Build();
        ui = new Control();
        AddChild(ui);
        ui.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var bg = new ColorRect { Color = Style.P.Felt };
        ui.AddChild(bg);
        bg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // The table fills the window; the lobby and log are panels over its
        // edges. Reflow either docks a panel (pulling the table's edge in)
        // or floats it over a scrim, as the width allows.
        tableArea = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" })
        {
            tableArea.AddThemeConstantOverride("margin_" + side, 16);
        }
        ui.AddChild(tableArea);
        tableArea.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // The table, with the game-over banner over it.
        var stack = new MarginContainer();
        tableArea.AddChild(stack);
        tableView = BuildTable();
        stack.AddChild(tableView);
        stack.GuiInput += e =>
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
            {
                SkipAnimation();
            }
        };
        emptyView = new CenterContainer();
        emptyView.AddChild(Style.Label("Pick an opponent to start a game.", 20, Style.P.Muted));
        stack.AddChild(emptyView);
        bannerLayer = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        stack.AddChild(bannerLayer);
        loadingView = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore, Visible = false };
        var loadPill = new PanelContainer();
        loadPill.AddThemeStyleboxOverride("panel", Lifted(Style.Box(Style.P.Panel, 12, Style.P.Line)));
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        row.AddChild(new Spinner());
        loadingLabel = Style.Label("", 18);
        row.AddChild(loadingLabel);
        loadPill.AddChild(row);
        loadingView.AddChild(loadPill);
        stack.AddChild(loadingView);
        loadingFade = new Drawer(loadingView, (c, t) => c.Modulate = Colors.White with { A = t });
        tableFade = new Drawer(tableView, (c, t) => c.Modulate = Colors.White with { A = t });

        scrim = new ColorRect
        {
            Color = new Color(0, 0, 0, 0.35f),
            Visible = false,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            TooltipText = "Click to close",
        };
        scrim.GuiInput += e =>
        {
            if (e is InputEventMouseButton { Pressed: true })
            {
                CloseDrawers();
            }
        };
        ui.AddChild(scrim);
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // Says what the dimmed table does, so closing isn't a guess.
        scrimHint = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        var pill = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        pill.AddThemeStyleboxOverride("panel", Style.Box(Style.P.Panel with { A = 0.9f }, 16, Style.P.Line));
        pill.AddChild(Style.Label("Click the table or press Esc to close", 14, Style.P.Muted));
        scrimHint.AddChild(pill);
        scrim.AddChild(scrimHint);
        scrimHint.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomWide);
        scrimHint.OffsetTop = -64;
        scrimHint.OffsetBottom = -24;
        logFloatBox = Lifted(Style.Box(Style.P.Panel, 8, Style.P.Line.Lerp(Style.P.Ink, 0.3f), 2));
        lobbyView = BuildLobby();
        ui.AddChild(lobbyView);
        lobbyView.SetAnchorsAndOffsetsPreset(LayoutPreset.LeftWide);
        lobbyView.OffsetRight = LobbyWidth;
        logPanel = BuildLog();
        ui.AddChild(logPanel);
        logPanel.SetAnchorsAndOffsetsPreset(LayoutPreset.RightWide);
        logPanel.OffsetLeft = -LogWidth - 16;
        logPanel.OffsetTop = 16;
        logPanel.OffsetRight = -16;
        logPanel.OffsetBottom = -16;
        ui.Resized += Reflow;
        lobbySlide = new Drawer(lobbyView, (c, t) =>
        {
            var x = -(1 - t) * c.Size.X;
            c.OffsetLeft = x;
            c.OffsetRight = x + LobbyWidth;
        });
        logSlide = new Drawer(logPanel, (c, t) =>
        {
            var x = (1 - t) * (LogWidth + 16);
            c.OffsetLeft = x - LogWidth - 16;
            c.OffsetRight = x - 16;
        });
        scrimFade = new Drawer(scrim, (c, t) => c.Modulate = Colors.White with { A = t });
        snap = true; // a rebuilt interface (Restyle) starts in place
        areaLeft = areaRight = float.NaN;

        fxLayer = new Control { MouseFilter = MouseFilterEnum.Ignore };
        ui.AddChild(fxLayer);
        fxLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        loginView = BuildLogin();
        ui.AddChild(loginView);
        loginView.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        loginView.Visible = loginShown;
        SetStatus(statusText);
        RenderBotPicks();
        RenderTable(); // no table until a game has come: launch shows what it waits for
    }

    const float LobbyWidth = 280, LogWidth = 260;

    // Rescale sizes the interface to the window, as the 1280x800 design
    // scaled to fit, but never below the screen's own scale: a smaller
    // window gets a narrower layout (Reflow), not smaller text.
    void Rescale()
    {
        var win = GetWindow();
        var size = (Vector2)win.Size;
        // The floor gives way below the narrowest layout (660x640), for
        // window managers that ignore MinSize.
        var dpi = DisplayServer.ScreenGetScale();
        var floor = dpi * Mathf.Min(1, Mathf.Min(size.X / (660 * dpi), size.Y / (640 * dpi)));
        var s = Mathf.Max(Mathf.Min(size.X / 1280, size.Y / 800), floor);
        win.ContentScaleSize = (Vector2I)(size / s);
    }

    // Reflow places the lobby and log for the current width and game, and
    // tightens the table's card fans when it is narrow.
    void Reflow()
    {
        var w = ui.Size.X;
        var inGame = tableView.Visible;
        var wide = w >= 1180;
        if (wide != wasWide)
        {
            wasWide = wide;
            logOpen = wide; // the log docks when there is room, and folds away when not
        }
        var lobbyDocked = !inGame;
        var logShown = inGame && logOpen;
        var logDocked = logShown && wide;
        lobbyClose.Visible = inGame;
        lobbyView.AddThemeStyleboxOverride("panel", inGame ? lobbyFloatBox : lobbyDockBox);
        if (logShown && !wide)
        {
            logPanel.AddThemeStyleboxOverride("panel", logFloatBox);
        }
        else
        {
            logPanel.RemoveThemeStyleboxOverride("panel");
        }
        // The hint sits in the uncovered strip of dimmed table.
        scrimHint.OffsetLeft = inGame && lobbyOpen ? LobbyWidth : 0;
        scrimHint.OffsetRight = logShown && !wide ? -LogWidth - 16 : 0;
        Drawer.Rapid = Rapid;
        lobbySlide.To(lobbyDocked || lobbyOpen, snap);
        logSlide.To(logShown, snap);
        scrimFade.To(inGame && lobbyOpen || logShown && !wide, snap);
        snap = false;
        var left = lobbyDocked ? Mathf.Max(LobbyWidth, lobbyView.Size.X) : 0;
        var right = logDocked ? -LogWidth - 16 : 0;
        if (left != areaLeft || right != areaRight)
        {
            // The table's edges travel with the panels, so its cards and
            // board slide over rather than jump.
            var still = snap || Rapid || float.IsNaN(areaLeft);
            areaLeft = left;
            areaRight = right;
            areaTween?.Kill();
            if (still)
            {
                tableArea.OffsetLeft = left;
                tableArea.OffsetRight = right;
            }
            else
            {
                areaTween = tableArea.CreateTween().SetParallel().SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
                areaTween.TweenProperty(tableArea, "offset_left", left, 0.2);
                areaTween.TweenProperty(tableArea, "offset_right", right, 0.2);
            }
        }
        logButton.ButtonPressed = logShown;
        var tableWidth = w - left + right - 32;
        var narrow = tableWidth < 900;
        myHand.AddThemeConstantOverride("separation", narrow ? -30 : 10);
        sequence.AddThemeConstantOverride("separation", narrow ? -44 : -28);
        // The show's panels repeat the crib and starter: when narrow, give
        // their columns to the panels so they sit two abreast.
        cribCol.Visible = deckCol.Visible = !(narrow && showingNow);
        // Below 800 tall the board gives up height first (640 tall: 120).
        board.MaxHeight = Mathf.Clamp(ui.Size.Y - 520, 120, 200);
    }

    static StyleBoxFlat Lifted(StyleBoxFlat b)
    {
        b.ShadowColor = new Color(0, 0, 0, 0.6f);
        b.ShadowSize = 28;
        return b;
    }

    // Drawer shows and hides a panel with a 0.2 s slide or fade. apply
    // places the panel for t, from 0 (hidden) to 1 (shown).
    sealed class Drawer(Control node, System.Action<Control, float> apply)
    {
        bool shown = true;
        float t = 1;
        Tween? tween;

        public void To(bool show, bool snap)
        {
            if (show == shown && tween == null)
            {
                if (show)
                {
                    apply(node, 1); // keeps its place after a resize
                }
                node.Visible = show;
                return;
            }
            if (show == shown)
            {
                return; // already on its way
            }
            shown = show;
            tween?.Kill();
            tween = null;
            node.Visible = true;
            if (snap || Rapid)
            {
                t = show ? 1 : 0;
                apply(node, t);
                node.Visible = show;
                return;
            }
            tween = node.CreateTween();
            tween.TweenMethod(Callable.From<float>(v => { t = v; apply(node, v); }), t, show ? 1f : 0f, 0.2)
                .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            tween.TweenCallback(Callable.From(() => { node.Visible = shown; tween = null; }));
        }

        // Rapid play skips the slides, as it skips other animation.
        public static bool Rapid;
    }

    void ToggleLobby()
    {
        lobbyOpen = !lobbyOpen;
        logOpen &= wasWide; // one floating panel at a time
        Reflow();
    }

    void ToggleLog()
    {
        logOpen = !logOpen;
        lobbyOpen = false;
        Reflow();
    }

    void CloseDrawers()
    {
        lobbyOpen = false;
        logOpen &= wasWide;
        Reflow();
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (e.IsActionPressed("ui_cancel") && scrim.Visible)
        {
            CloseDrawers();
            GetViewport().SetInputAsHandled();
        }
    }

    // UpdateMenuBadge marks the menu button when the lobby has news:
    // an invite for me, or my turn in another game.
    void UpdateMenuBadge()
    {
        var news = invites.Any(i => i.Incoming) ||
            games.Any(kv => kv.Key != selected && kv.Value.Game.YourTurn && kv.Value.Game.Status == GameStatus.Active);
        menuButton.Text = news ? "☰ •" : "☰";
        foreach (var k in new[] { "font_color", "font_hover_color" })
        {
            if (news)
            {
                menuButton.AddThemeColorOverride(k, Style.P.Accent);
            }
            else
            {
                menuButton.RemoveThemeColorOverride(k);
            }
        }
    }

    // Restyle rebuilds the interface in the current palette.
    void Restyle()
    {
        RemoveChild(ui);
        ui.QueueFree();
        bannerFor = null;
        logGame = null;
        BuildUi();
        RenderAll();
    }

    // ChangeServer switches to the server typed in the Server field, once
    // its guessed address (ServerUrl) answers like a Cribbage server; the
    // field keeps what was typed until then, so a typo reads as a typo.
    // It reports whether a check is under way.
    bool ChangeServer()
    {
        var typed = serverEdit.Text.Trim();
        if (typed == "" || typed == settings.Server)
        {
            return false;
        }
        var url = ServerUrl(typed);
        if (!SafeServer(url))
        {
            LoginMessage("Use a secure (https:// or wss://) address for a server on the internet.");
            return true;
        }
        LoginMessage($"Looking for a Cribbage server at {typed}…", true);
        Fetch(HttpBase(url) + "/api/config", body =>
        {
            if (serverEdit.Text.Trim() != typed)
            {
                return; // edited while checking
            }
            if (!IsServerConfig(body))
            {
                LoginMessage($"No Cribbage server answered at {typed}. Check the address.");
                return;
            }
            LoginMessage($"Found the server at {typed}.", true);
            serverEdit.Text = url;
            settings.Server = url;
            Connect();
        });
        return true;
    }

    static bool IsServerConfig(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("iceServers", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // LockServer makes the Server field read-only, with a button to unlock
    // it, so a working server isn't changed by accident.
    void LockServer(bool locked)
    {
        serverEdit.Editable = !locked;
        serverUnlock.Visible = locked;
    }

    // LoginMessage shows text under the login form: an error, or (ok) news.
    void LoginMessage(string text, bool ok = false)
    {
        loginError.Text = text;
        loginError.AddThemeColorOverride("font_color", ok ? Style.P.Accent : Style.P.Theirs);
    }

    void ShowLogin(bool show)
    {
        loginShown = show && !opts.Autoplay;
        loginView.Visible = loginShown;
        UpdateLoading();
        if (loginShown && !shownOnce && conn is { IsOpen: true })
        {
            // --show: open a sign-in screen once connected, for screenshots.
            shownOnce = true;
            switch (opts.Show)
            {
                case "username":
                    newEmail = opts.User != "" ? opts.User : "you@example.com";
                    SetLoginStage(LoginStage.Username);
                    break;
                case "code":
                    userEdit.Text = opts.User != "" ? opts.User : userEdit.Text;
                    RequestCode();
                    break;
                case "device":
                    StartDevice();
                    break;
            }
        }
        FocusLogin();
    }

    Control BuildLobby()
    {
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(LobbyWidth, 0) };
        panel.AddThemeStyleboxOverride("panel", Style.Box(Style.P.Page, 0));
        lobbyDockBox = Style.Box(Style.P.Page, 0);
        // Floating over the table, the lobby is lifted off it: an edge and
        // a shadow, so it never reads as part of the dimmed felt.
        lobbyFloatBox = Lifted(Style.Box(Style.P.Page, 0));
        lobbyFloatBox.BorderColor = Style.P.Line.Lerp(Style.P.Ink, 0.3f);
        lobbyFloatBox.BorderWidthRight = 2;
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        panel.AddChild(scroll);
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(box);

        var title = new HBoxContainer();
        title.AddChild(Style.Label("♠ Cribbage", 24, Style.P.Accent));
        title.AddChild(Style.Expand());
        muteButton = Style.Button("", ToggleMute);
        title.AddChild(muteButton);
        UpdateMuteButton();
        var gear = Style.Button("⚙", ShowSettings);
        gear.TooltipText = "Settings";
        title.AddChild(gear);
        lobbyClose = Style.Button("✕", CloseDrawers);
        lobbyClose.TooltipText = "Close (Esc)";
        title.AddChild(lobbyClose);
        box.AddChild(title);
        var acct = new HBoxContainer();
        who = Style.Label(me != null ? $"{me.Nickname} ({me.Username})" : "", 13, Style.P.Muted);
        who.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        who.ClipText = true;
        acct.AddChild(who);
        status = Style.Label("", 13, Style.P.Muted);
        acct.AddChild(status);
        acct.AddChild(Style.Button("Sign out", Logout));
        box.AddChild(acct);

        box.AddChild(Heading("New game"));
        botPicks = new VBoxContainer();
        box.AddChild(botPicks);
        var people = new HBoxContainer();
        people.AddChild(Style.Button("Find a match", () => Send(new ClientMessage { FindMatch = new FindMatch() })));
        people.AddChild(Style.Button("Open game", () => CreateGame("")));
        people.AddChild(Style.Button("↻", () => Send(new ClientMessage { ListGames = new ListGames() })));
        box.AddChild(people);
        notice = Style.Label("", 14, Style.P.Accent);
        notice.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        box.AddChild(notice);

        box.AddChild(Heading("Play someone you know"));
        var inviteRow = new HBoxContainer();
        inviteUser = new LineEdit { PlaceholderText = "Their username", MaxLength = 32, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        inviteUser.TextSubmitted += _ => SendInvite();
        inviteRow.AddChild(inviteUser);
        inviteRow.AddChild(Style.Button("Invite", SendInvite));
        box.AddChild(inviteRow);
        var codeButton = Style.Button("Get an invite code", () => Send(new ClientMessage { SendInvite = new SendInvite() }));
        codeButton.TooltipText = "A code to text or read to someone; it lasts 48 hours";
        box.AddChild(codeButton);
        var codeRow = new HBoxContainer();
        codeEdit = new LineEdit { PlaceholderText = "Have a code? ABC-DEF", MaxLength = 12, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        codeEdit.TextSubmitted += _ => RedeemCode();
        codeRow.AddChild(codeEdit);
        codeRow.AddChild(Style.Button("Join", RedeemCode));
        box.AddChild(codeRow);
        invitesHeading = Heading("Invites");
        box.AddChild(invitesHeading);
        inviteList = new VBoxContainer();
        inviteList.AddThemeConstantOverride("separation", 6);
        box.AddChild(inviteList);

        box.AddChild(Heading("Your games"));
        myList = new VBoxContainer();
        box.AddChild(myList);
        box.AddChild(Heading("Open games"));
        openList = new VBoxContainer();
        box.AddChild(openList);
        box.AddChild(Heading("Recently finished"));
        recentList = new VBoxContainer();
        box.AddChild(recentList);
        box.AddChild(Style.Button("History and records", ShowHistory));
        return panel;
    }

    static Label Heading(string text) => Style.Label(text.ToUpperInvariant(), 12, Style.P.Muted);

    // ---------------------------------------------------------------
    // Invites

    void SendInvite()
    {
        var name = inviteUser.Text.Trim();
        if (name == "")
        {
            return;
        }
        Send(new ClientMessage { SendInvite = new SendInvite { Username = name } });
        inviteUser.Text = "";
    }

    void RedeemCode()
    {
        var code = codeEdit.Text.Trim();
        if (code == "")
        {
            return;
        }
        Send(new ClientMessage { RedeemCode = new RedeemCode { Code = code } });
        codeEdit.Text = "";
    }

    void Respond(Invite inv, bool accept) =>
        Send(new ClientMessage { RespondInvite = new RespondInvite { InviteId = inv.InviteId, Accept = accept } });

    void SetInvites(IEnumerable<Invite> list, bool pushed)
    {
        var known = invites.Select(i => i.InviteId).ToHashSet();
        var next = list.ToList();
        if (pushed && next.Any(i => i.Incoming && !known.Contains(i.InviteId)))
        {
            var from = next.First(i => i.Incoming && !known.Contains(i.InviteId)).From.Nickname;
            Notice($"{from} invited you to a game");
            Sfx.Play("turn");
        }
        invites = next;
        RenderInvites();
    }

    static string TimeLeft(long expires)
    {
        var left = System.DateTimeOffset.FromUnixTimeMilliseconds(expires) - System.DateTimeOffset.UtcNow;
        return left.TotalHours >= 1 ? $"{(int)left.TotalHours} h left" : $"{System.Math.Max(1, (int)System.Math.Ceiling(left.TotalMinutes))} min left";
    }

    void RenderInvites()
    {
        UpdateMenuBadge();
        Clear(inviteList);
        invitesHeading.Visible = invites.Count > 0;
        foreach (var inv in invites)
        {
            var panel = new PanelContainer();
            panel.AddThemeStyleboxOverride("panel", Style.Box(Style.P.Button, 6, inv.Incoming ? Style.P.Accent : Style.P.Line));
            var col = new VBoxContainer();
            panel.AddChild(col);
            var top = new HBoxContainer();
            col.AddChild(top);
            Label text;
            if (inv.Incoming)
            {
                text = Style.Label($"{inv.From.Nickname} invited you", 14);
            }
            else if (inv.Code != "")
            {
                text = Style.Label($"Code  {inv.Code}", 16, Style.P.Accent);
                text.TooltipText = "Give this to the person you want to play";
                text.MouseFilter = MouseFilterEnum.Pass;
            }
            else
            {
                text = Style.Label($"Waiting for {inv.To.Nickname}", 14);
            }
            text.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            text.ClipText = true;
            top.AddChild(text);
            top.AddChild(Style.Label(TimeLeft(inv.Expires), 12, Style.P.Muted));
            var acts = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
            col.AddChild(acts);
            var i = inv;
            if (inv.Incoming)
            {
                acts.AddChild(Style.Primary("Play", () => Respond(i, true)));
                acts.AddChild(Style.Button("No thanks", () => Respond(i, false)));
            }
            else
            {
                if (inv.Code != "")
                {
                    acts.AddChild(Style.Button("Copy", () => DisplayServer.ClipboardSet(i.Code)));
                }
                acts.AddChild(Style.Button("Cancel", () => Respond(i, false)));
            }
            inviteList.AddChild(panel);
        }
    }

    void ToggleMute()
    {
        settings.Muted = !settings.Muted;
        UpdateSound();
        UpdateMuteButton();
    }

    void UpdateMuteButton()
    {
        muteButton.Text = settings.Muted ? "🔇" : "🔊";
        muteButton.TooltipText = settings.Muted ? "Unmute sounds" : "Mute sounds";
    }

    void ShowSettings()
    {
        var pop = new PopupPanel();
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 10);
        pop.AddChild(box);
        box.AddChild(Heading("Settings"));
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        row.AddChild(Style.Label("Theme"));
        var themes = new OptionButton();
        for (var i = 0; i < Style.Palettes.Length; i++)
        {
            themes.AddItem(Style.Palettes[i].Label, i);
            if (Style.Palettes[i] == Style.P)
            {
                themes.Selected = i;
            }
        }
        themes.ItemSelected += i =>
        {
            settings.Theme = Style.Palettes[i].Name;
            Style.Use(settings.Theme);
            pop.Hide();
            Restyle();
        };
        row.AddChild(themes);
        box.AddChild(row);
        var boardRow = new HBoxContainer();
        boardRow.AddThemeConstantOverride("separation", 10);
        boardRow.AddChild(Style.Label("Board"));
        var styles = new OptionButton();
        styles.AddItem("Serpentine");
        styles.AddItem("Long track");
        styles.Selected = settings.Board == "long" ? 1 : 0;
        styles.ItemSelected += i =>
        {
            settings.Board = i == 1 ? "long" : "serpentine";
            pop.Hide();
            Restyle();
        };
        boardRow.AddChild(styles);
        box.AddChild(boardRow);
        var rapid = new CheckBox { Text = "Rapid play (no animation or sound)", ButtonPressed = settings.Rapid };
        rapid.Toggled += on =>
        {
            settings.Rapid = on;
            UpdateSound();
            if (on)
            {
                SkipAnimation();
            }
        };
        box.AddChild(rapid);
        var hindsight = new CheckBox { Text = "Show best keep after my hand is counted", ButtonPressed = settings.Hindsight };
        hindsight.Toggled += on => settings.Hindsight = on;
        box.AddChild(hindsight);
        var mute = new CheckBox { Text = "Mute sounds", ButtonPressed = settings.Muted };
        mute.Toggled += on =>
        {
            settings.Muted = on;
            UpdateSound();
            UpdateMuteButton();
        };
        box.AddChild(mute);
        if (me != null)
        {
            box.AddChild(Style.Button("Account…", () => { pop.Hide(); ShowAccount(); }));
        }
        box.AddChild(Links(pop.Hide));
        ui.AddChild(pop);
        pop.PopupHide += pop.QueueFree;
        pop.Popup(new Rect2I((Vector2I)(GetGlobalMousePosition() + new Vector2(-40, 24)), Vector2I.Zero));
    }

    void Logout()
    {
        settings.Token = "";
        me = null;
        CloseAccountWindows();
        games.Clear();
        invites.Clear();
        selected = null;
        // End the session on the server too. It then closes the connection,
        // and the reconnect comes up unauthenticated, since the token is gone.
        if (conn == null || conn.Send(new ClientMessage { Logout = new Logout() }) == 0)
        {
            Connect(); // a fresh, unauthenticated connection
        }
        ShowLogin(true);
        RenderAll();
    }

    Control BuildTable()
    {
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 12);

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        box.AddChild(top);
        menuButton = Style.Button("☰", ToggleLobby);
        menuButton.TooltipText = "Games, invites and settings";
        top.AddChild(menuButton);
        top.AddChild(Plate(out oppName, out oppScore, Style.P.Theirs));
        oppHand = Fan(-30);
        top.AddChild(oppHand);
        phaseLabel = Style.Label("", 14, Style.P.Muted);
        phaseLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        phaseLabel.HorizontalAlignment = HorizontalAlignment.Right;
        phaseLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        top.AddChild(phaseLabel);
        resignButton = Style.Button("Resign", ConfirmResign);
        top.AddChild(resignButton);
        logButton = Style.Button("Log", ToggleLog);
        logButton.ToggleMode = true;
        logButton.TooltipText = "Show or hide the game log";
        top.AddChild(logButton);

        board = new Board(settings.Board);
        box.AddChild(board);

        var mid = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        mid.AddThemeConstantOverride("separation", 20);
        box.AddChild(mid);
        var crib = new VBoxContainer { CustomMinimumSize = new Vector2(130, 0) };
        cribCol = crib;
        cribLabel = Style.Label("Crib", 14, Style.P.Muted);
        cribLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        crib.AddChild(cribLabel);
        cribCards = Fan(-30);
        crib.AddChild(cribCards);
        mid.AddChild(crib);

        var center = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        center.AddThemeConstantOverride("separation", 6);
        countLabel = Style.Label("", 22, Style.P.Accent);
        center.AddChild(countLabel);
        sequence = Fan(-28);
        center.AddChild(sequence);
        earlier = Fan(-18);
        center.AddChild(earlier);
        // The show's hands and crib sit side by side, so a whole hand fits
        // on screen with the log beside it.
        shows = new HFlowContainer();
        shows.AddThemeConstantOverride("h_separation", 8);
        shows.AddThemeConstantOverride("v_separation", 8);
        center.AddChild(shows);
        mid.AddChild(center);

        var deck = new VBoxContainer();
        deckCol = deck;
        deck.AddChild(Style.Label("Starter", 14, Style.P.Muted));
        starterSlot = Fan(-74);
        deck.AddChild(starterSlot);
        mid.AddChild(deck);

        // Your plate, hand and prompt share one row: plate left, hand
        // centred, prompt and Discard right.
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        box.AddChild(row);
        var left = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1, Alignment = BoxContainer.AlignmentMode.Begin };
        var plate = Plate(out meName, out meScore, Style.P.Mine);
        plate.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        left.AddChild(plate);
        row.AddChild(left);
        myHand = Fan(10);
        myHand.CustomMinimumSize = new Vector2(0, CardFace.Normal.Y + 20);
        myHand.Alignment = BoxContainer.AlignmentMode.Center;
        row.AddChild(myHand);
        var act = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1, SizeFlagsVertical = SizeFlags.ShrinkCenter };
        act.AddThemeConstantOverride("separation", 8);
        prompt = Style.Label("", 18);
        prompt.HorizontalAlignment = HorizontalAlignment.Right;
        prompt.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        act.AddChild(prompt);
        discardButton = Style.Primary("Discard", Discard);
        discardButton.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        act.AddChild(discardButton);
        row.AddChild(act);
        return box;
    }

    // Clip shortens a long name to fit the table's plates and labels.
    static string Clip(string name) => name.Length > 16 ? name[..15] + "…" : name;

    static HBoxContainer Fan(int separation)
    {
        var h = new HBoxContainer();
        h.AddThemeConstantOverride("separation", separation);
        return h;
    }

    static Control Plate(out Label name, out Label score, Color color)
    {
        var p = new PanelContainer();
        p.AddThemeStyleboxOverride("panel", Style.Box(Style.P.Panel with { A = 0.6f }, 8, color));
        var h = new HBoxContainer();
        h.AddThemeConstantOverride("separation", 14);
        p.AddChild(h);
        name = Style.Label("", 16);
        h.AddChild(name);
        score = Style.Label("0", 22, color);
        h.AddChild(score);
        return p;
    }

    Control BuildLog()
    {
        var panel = new PanelContainer();
        var box = new VBoxContainer();
        panel.AddChild(box);
        var head = new HBoxContainer();
        var heading = Heading("Game log");
        heading.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        head.AddChild(heading);
        var close = Style.Button("✕", ToggleLog);
        close.TooltipText = "Hide the log";
        head.AddChild(close);
        box.AddChild(head);
        log = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollFollowing = true,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SelectionEnabled = true,
        };
        log.AddThemeFontSizeOverride("normal_font_size", 14);
        box.AddChild(log);
        return panel;
    }

    // ---------------------------------------------------------------
    // Rendering

    void RenderAll()
    {
        if (who != null)
        {
            who.Text = me != null ? $"{me.Nickname} ({me.Username})" : "";
        }
        RenderLobby();
        RenderInvites();
        RenderTable();
        UpdateTitle();
    }

    // UpdateLoading says what the client is waiting for, while there is
    // nothing to play yet: the connection, signing in, or the game itself.
    void UpdateLoading()
    {
        var gs = selected != null && games.TryGetValue(selected, out var s) ? s : null;
        string? text = null;
        if (loginShown || statusText == "out of date")
        {
            text = null;
        }
        else if (conn is not { IsOpen: true })
        {
            text = statusText.StartsWith("can't reach") ? "Can't reach the server. Still trying…" :
                statusText == "reconnecting…" ? "Reconnecting to the server…" : "Connecting to the server…";
        }
        else if (me == null)
        {
            text = settings.Token != "" ? "Signing in…" : null;
        }
        else if (gs != null && gs.Update == null)
        {
            text = "Loading your game…";
        }
        else if (gs == null && !listed)
        {
            text = "Loading your games…";
        }
        // A reconnect keeps the table in view: it is only waiting.
        if (text != null)
        {
            loadingLabel.Text = text;
        }
        loadingFade.To(text != null, false);
        emptyView.Visible = gs == null && me != null && text == null;
    }

    void SetStatus(string text)
    {
        statusText = text;
        if (loadingLabel != null)
        {
            UpdateLoading();
        }
        status.Text = text == "online" ? "● online" : text;
        status.AddThemeColorOverride("font_color", text == "online" ? Style.P.Mine : Style.P.Muted);
    }

    void Notice(string text) => notice.Text = text;

    void UpdateTitle()
    {
        var turn = games.Values.Any(g => g.Game.YourTurn && g.Game.Status == GameStatus.Active);
        GetWindow().Title = turn ? "● Your turn — Cribbage" : "Cribbage";
    }

    void RenderBotPicks()
    {
        Clear(botPicks);
        foreach (var (name, label, blurb) in bots)
        {
            var b = Style.Button(label, () => CreateGame(name));
            b.TooltipText = blurb;
            b.Alignment = HorizontalAlignment.Left;
            botPicks.AddChild(b);
        }
    }

    void RenderLobby()
    {
        Clear(myList);
        foreach (var (id, gs) in games)
        {
            var g = gs.Game;
            if (g.Status == GameStatus.Finished)
            {
                continue;
            }
            var tag = g.Status == GameStatus.Waiting ? "open" : g.YourTurn ? "your turn" : "";
            myList.AddChild(GameItem(g, tag, () => Select(id)));
        }
        if (myList.GetChildCount() == 0)
        {
            myList.AddChild(Style.Label("No games in progress", 14, Style.P.Muted));
        }
        Clear(openList);
        foreach (var g in openGames)
        {
            var id = g.GameId;
            openList.AddChild(Item($"{g.Players[0].Nickname}", "join",
                () => Send(new ClientMessage { JoinGame = new JoinGame { GameId = id } }), false));
        }
        if (openList.GetChildCount() == 0)
        {
            openList.AddChild(Style.Label("Nobody is waiting", 14, Style.P.Muted));
        }
        Clear(recentList);
        foreach (var g in recentGames.Take(10))
        {
            var id = g.GameId;
            var res = g.Winner == g.Seat ? "won" : g.Winner < 0 ? "cancelled" : "lost";
            recentList.AddChild(GameItem(g, res, () => { if (games.ContainsKey(id)) Select(id); }));
        }
        if (recentList.GetChildCount() == 0)
        {
            recentList.AddChild(Style.Label("None yet", 14, Style.P.Muted));
        }
    }

    Control GameItem(GameSummary g, string tag, System.Action onClick)
    {
        var score = g.Status != GameStatus.Waiting && g.Scores.Count == 2 ? $"  {g.Scores[g.Seat]}–{g.Scores[1 - g.Seat]}" : "";
        return Item($"vs {Text.Opponent(g)}{score}", tag, onClick, g.GameId == selected);
    }

    static Button Item(string text, string tag, System.Action onClick, bool current)
    {
        var b = Style.Button(tag == "" ? text : $"{text}  · {tag}", onClick);
        b.Alignment = HorizontalAlignment.Left;
        b.ClipText = true;
        b.AddThemeFontSizeOverride("font_size", 14);
        if (current)
        {
            b.AddThemeStyleboxOverride("normal", Style.Box(Style.P.ButtonHover, 6, Style.P.Accent));
        }
        else if (tag == "your turn" || tag == "join")
        {
            b.AddThemeColorOverride("font_color", Style.P.Accent);
        }
        return b;
    }

    static void Clear(Node n)
    {
        foreach (var c in n.GetChildren())
        {
            n.RemoveChild(c);
            c.QueueFree();
        }
    }

    // RenderTable draws the selected game's view; with animate, what is new
    // since the last render arrives with an animation.
    void RenderTable(bool animate = false)
    {
        var gs = selected != null && games.TryGetValue(selected, out var s) ? s : null;
        // A game shows once its state has come; until then, UpdateLoading
        // says it is on its way.
        var ready = gs is { Update: not null };
        tableFade.To(ready, !ready);
        UpdateLoading();
        Reflow();
        UpdateMenuBadge();
        RenderLog(gs);
        if (gs is not { Update: not null })
        {
            Clear(bannerLayer);
            bannerFor = null;
            return;
        }
        var v = gs.V;
        var g = v.Game; // as far as the replay has got, not the latest update
        var meSeat = gs.Me;
        var opp = 1 - meSeat;
        var finished = g.Status == GameStatus.Finished;
        var oppPlayer = opp < g.Players.Count ? g.Players[opp] : null;
        var theirName = Clip(Text.Opponent(g));
        oppName.Text = oppPlayer is { Bot: not "" } ? Text.BotLabel(oppPlayer.Bot) :
            oppPlayer is { UserId: not 0 } ? $"{theirName}  ·  {(oppPlayer.Connected ? "online" : "away")}" : theirName;
        meName.Text = me != null ? $"{Clip(me.Nickname)}  ·  you" : "You";
        oppScore.Text = v.Scores[opp].ToString();
        meScore.Text = v.Scores[meSeat].ToString();
        board.Set(g.GameId, meSeat, v.Scores, v.Trail, "You", theirName, animate);
        phaseLabel.Text = finished ? "Game over" : g.Status == GameStatus.Waiting ? "Waiting" :
            v.HandNumber > 0 ? $"Hand {v.HandNumber} · {(v.Showing ? "The show" : v.Phase == Phase.Pegging ? "Pegging" : "Discard")}" : "";
        resignButton.Text = g.Status == GameStatus.Waiting ? "Cancel game" : "Resign";
        resignButton.Visible = !finished;

        // Their hand: backs, or their cards once shown.
        Clear(oppHand);
        if (v.OppReveal != null)
        {
            foreach (var c in v.OppReveal)
            {
                oppHand.AddChild(new CardFace(c, CardFace.Small));
            }
        }
        else
        {
            for (var i = 0; i < v.OppHandSize; i++)
            {
                var f = new CardFace(null, CardFace.Small);
                oppHand.AddChild(f);
                if (animate && v.FreshOpp)
                {
                    f.Enter(CardFace.Entry.DealInOpp, i * .06);
                }
            }
        }

        // The deck, with the starter on top.
        Clear(starterSlot);
        starterSlot.AddChild(new CardFace(null, CardFace.Normal));
        var top = new CardFace(v.Starter, CardFace.Normal);
        starterSlot.AddChild(top);
        if (animate && v.FreshStarter)
        {
            top.Enter(CardFace.Entry.FlipIn);
        }

        // The crib: my discards face up, theirs face down, until it is shown.
        var cribMine = v.Dealer == meSeat;
        cribLabel.Text = v.Dealer < 0 ? "Crib" : cribMine ? "Your crib" : $"{theirName}'s crib";
        cribLabel.AddThemeColorOverride("font_color", v.Dealer < 0 ? Style.P.Muted : cribMine ? Style.P.Mine : Style.P.Theirs);
        Clear(cribCards);
        if (v.CribOpen != null)
        {
            foreach (var c in v.CribOpen)
            {
                cribCards.AddChild(new CardFace(c, CardFace.Small));
            }
        }
        else
        {
            var cards = new List<uint?>();
            if (v.OppDiscarded)
            {
                cards.Add(null);
                cards.Add(null);
            }
            cards.AddRange(v.MyDiscards.Select(c => (uint?)c));
            for (var i = 0; i < cards.Count; i++)
            {
                var f = new CardFace(cards[i], CardFace.Small);
                cribCards.AddChild(f);
                if (animate && v.FreshCrib && i >= cards.Count - 2)
                {
                    f.Enter(cards[i] == null ? CardFace.Entry.DealInOpp : CardFace.Entry.DealIn);
                }
            }
        }

        // Middle: pegging, or the show.
        var showing = v.Shows.Count > 0 && (v.Showing || v.Phase == Phase.Discard || finished);
        if (showing != showingNow)
        {
            showingNow = showing;
            Reflow();
        }
        // During the show your hand is empty; don't hold its row open.
        myHand.CustomMinimumSize = new Vector2(0, showing && v.Hand.Count == 0 ? 0 : CardFace.Normal.Y + 20);
        countLabel.Text = showing ? (v.Showing ? "The show" : "Last hand") : v.Phase == Phase.Pegging ? $"Count {v.Count}" : "";
        if (animate && v.Hot)
        {
            countLabel.PivotOffset = countLabel.Size / 2;
            var tw = countLabel.CreateTween();
            countLabel.Scale = new Vector2(1.35f, 1.35f);
            tw.TweenProperty(countLabel, "scale", Vector2.One, .45).SetTrans(Tween.TransitionType.Elastic).SetEase(Tween.EaseType.Out);
        }
        Clear(sequence);
        Clear(earlier);
        Clear(shows);
        if (showing)
        {
            foreach (var e in v.Shows)
            {
                var row = ShowRow(g, e, v.Best is { } b && b.Show == e ? b : null);
                shows.AddChild(row);
                if (animate && v.FreshShows.Contains(e))
                {
                    row.Modulate = row.Modulate with { A = 0 };
                    row.CreateTween().TweenProperty(row, "modulate:a", 1f, .3);
                }
            }
        }
        else
        {
            for (var i = 0; i < v.Played.Count; i++)
            {
                var pc = v.Played[i];
                var current = i >= v.SeqStart;
                var (box, face) = PlayedCard(pc, meSeat, current ? CardFace.Normal : CardFace.Small);
                (current ? sequence : earlier).AddChild(box);
                if (animate && v.Fresh.Contains(pc.Card))
                {
                    face.Enter(pc.Seat == meSeat ? CardFace.Entry.DealIn : CardFace.Entry.DealInOpp);
                }
            }
        }

        // My hand, by rank.
        Clear(myHand);
        var discarding = v.Phase == Phase.Discard && v.MustAct && !v.Busy;
        var myPlay = v.Phase == Phase.Pegging && v.MustAct && !v.Busy;
        var hand = v.Hand.OrderBy(c => c % 13).ThenBy(c => c).ToList();
        for (var i = 0; i < hand.Count; i++)
        {
            var c = hand[i];
            var face = new CardFace(c, CardFace.Normal);
            if (discarding)
            {
                face.Clickable = true;
                face.Selected = picked.Contains(c);
                face.Clicked += () => TogglePick(c);
            }
            else if (myPlay)
            {
                var play = v.Legal.FirstOrDefault(a => a.Kind == ActionKind.Play && a.Cards[0] == c);
                face.Clickable = play != null;
                face.Dim = play == null;
                if (play != null)
                {
                    face.Clicked += () => Act(play);
                }
            }
            myHand.AddChild(face);
            if (animate && v.Fresh.Contains(c) && !v.Played.Any(p => p.Card == c))
            {
                face.Enter(CardFace.Entry.DealIn, i * .07);
            }
        }
        discardButton.Visible = discarding;
        discardButton.Disabled = picked.Count != 2;
        discardButton.Text = picked.Count == 2 ? "Discard" : $"Pick {2 - picked.Count} more";

        var go = false;
        if (finished)
        {
            prompt.Text = Text.GameOver(g);
        }
        else if (g.Status == GameStatus.Waiting)
        {
            prompt.Text = "Waiting for someone to join…";
        }
        else if (v.Busy)
        {
            prompt.Text = "";
        }
        else if (discarding)
        {
            prompt.Text = cribMine ? "Choose two cards for your crib" : $"Choose two cards for {theirName}'s crib";
            go = true;
        }
        else if (v.Phase == Phase.Discard)
        {
            prompt.Text = awaiting || v.Discarded ? $"Waiting for {theirName} to discard…" : "";
        }
        else if (myPlay)
        {
            prompt.Text = "Your turn — play a card";
            go = true;
        }
        else if (v.Phase == Phase.Pegging)
        {
            prompt.Text = $"{theirName} to play…";
        }
        else
        {
            prompt.Text = "";
        }
        prompt.AddThemeColorOverride("font_color", go ? Style.P.Accent : Style.P.Ink);

        RenderBanner(gs, animate);
        v.ClearHints();
    }

    static (Control, CardFace) PlayedCard(PlayedCard pc, int meSeat, Vector2 size)
    {
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 3);
        var face = new CardFace(pc.Card, size);
        box.AddChild(face);
        var bar = new ColorRect
        {
            Color = pc.Seat == meSeat ? Style.P.Mine : Style.P.Theirs,
            CustomMinimumSize = new Vector2(size.X - 16, 3),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
        };
        box.AddChild(bar);
        return (box, face);
    }

    // ShowRow is one hand or crib of the show, as a column: whose and the
    // points, the cards, then how they score. It is tinted in the seat's
    // colour.
    static Control ShowRow(GameSummary g, Event e, (Event Show, List<uint> Cards, int Points, List<uint> Discards)? best)
    {
        var who = Text.SeatName(g, e.Seat);
        var whose = who == "You" ? "Your" : who + "'s";
        var seat = e.Seat == g.Seat ? Style.P.Mine : Style.P.Theirs;
        var panel = ScorePanel($"{whose} {(e.Kind == EventKind.ShowCrib ? "crib" : "hand")}", e.Points, seat,
            e.Cards, e.Card, Text.Breakdown(e.Show));
        if (best is not { } b)
        {
            return panel;
        }
        // A better keep gets its own box under the hand: the four cards to
        // have kept, and the two to have thrown instead.
        var thrown = e.Cards.Concat(b.Discards).Except(b.Cards).Select(Text.Card);
        var better = ScorePanel("Better discard", b.Points, Style.P.Accent, b.Cards, e.Card,
            $"Throw {string.Join(" ", thrown)} instead of {string.Join(" ", b.Discards.Select(Text.Card))}");
        var col = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkBegin };
        col.AddThemeConstantOverride("separation", 6);
        col.AddChild(panel);
        col.AddChild(better);
        return col;
    }

    // ScorePanel is one box of the show: a title and points, the four
    // cards plus the starter, and a line of detail.
    static Control ScorePanel(string title, int points, Color color, IEnumerable<uint> hand, uint starter, string detail)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkBegin, CustomMinimumSize = new Vector2(200, 0) };
        panel.AddThemeStyleboxOverride("panel", Style.Box(Style.P.Panel.Lerp(color, 0.12f) with { A = 0.75f }, 8, color with { A = 0.55f }));
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 4);
        panel.AddChild(col);
        var head = new HBoxContainer();
        var label = Style.Label(title, 14, color);
        label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        head.AddChild(label);
        head.AddChild(Style.Label($"{points}", 22, color));
        col.AddChild(head);
        var cards = new HBoxContainer();
        cards.AddThemeConstantOverride("separation", 6);
        var fan = Fan(-14);
        foreach (var c in hand)
        {
            fan.AddChild(new CardFace(c, CardFace.Small));
        }
        cards.AddChild(fan);
        var plus = Style.Label("+", 16, Style.P.Muted);
        plus.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        cards.AddChild(plus);
        cards.AddChild(new CardFace(starter, CardFace.Small));
        col.AddChild(cards);
        var text = Style.Label(detail, 13, Style.P.Muted);
        text.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        col.AddChild(text);
        return panel;
    }

    // RenderLog appends the selected game's new log lines, starting over
    // when the game changes.
    void RenderLog(GameState? gs)
    {
        if (gs == null)
        {
            log.Clear();
            logGame = null;
            return;
        }
        if (logGame != gs.Game.GameId || logShown > gs.Log.Count)
        {
            log.Clear();
            logGame = gs.Game.GameId;
            logShown = System.Math.Max(0, gs.Log.Count - 300);
        }
        var p = Style.P;
        foreach (var l in gs.Log.Skip(logShown))
        {
            var color = l.Neutral ? p.Muted : l.Mine ? p.Mine : p.Theirs;
            if (!l.Neutral && l.Points == 0)
            {
                color = color.Lerp(p.Ink, .55f);
            }
            log.AppendText($"[color=#{color.ToHtml(false)}]{Escape(l.Text)}[/color]" +
                (l.Points > 0 ? $" [b][color=#{p.Accent.ToHtml(false)}]+{l.Points}[/color][/b]" : "") + "\n");
        }
        logShown = gs.Log.Count;
        while (log.GetParagraphCount() > 400)
        {
            log.RemoveParagraph(0);
        }
    }

    static string Escape(string s) => s.Replace("[", "[lb]");

    void RenderBanner(GameState gs, bool animate)
    {
        var v = gs.V;
        var g = gs.Game;
        if (v.Over is not { } over || v.BannerClosed || v.Busy)
        {
            Clear(bannerLayer);
            bannerFor = null;
            return;
        }
        if (bannerFor == g.GameId)
        {
            return;
        }
        bannerFor = g.GameId;
        Clear(bannerLayer);
        var meSeat = gs.Me;
        var won = over.Winner == meSeat;
        var loser = v.Scores[1 - over.Winner];
        var skunk = over.Resigned ? 0 : loser < 61 ? 2 : loser < 91 ? 1 : 0;
        var opp = 1 - meSeat;
        var bot = opp < g.Players.Count ? g.Players[opp].Bot : "";

        var panel = new PanelContainer { MouseFilter = MouseFilterEnum.Stop };
        var sb = Style.Box(Style.P.Panel, 16, Style.P.Accent, 2);
        sb.ContentMarginLeft = sb.ContentMarginRight = 36;
        sb.ContentMarginTop = sb.ContentMarginBottom = 22;
        sb.ShadowColor = new Color(0, 0, 0, .5f);
        sb.ShadowSize = 18;
        panel.AddThemeStyleboxOverride("panel", sb);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        panel.AddChild(box);
        Label Centered(string text, int size, Color c)
        {
            var l = Style.Label(text, size, c);
            l.HorizontalAlignment = HorizontalAlignment.Center;
            box.AddChild(l);
            return l;
        }
        Centered(won ? "You win!" : "You lose", 34, won ? Style.P.Accent : Style.P.Ink);
        Centered($"{v.Scores[meSeat]} – {v.Scores[opp]}", 26, Style.P.Ink);
        if (skunk > 0)
        {
            Centered(skunk == 2 ? "Double skunk!" : "Skunk!", 18, Style.P.Theirs);
        }
        if (over.Resigned)
        {
            Centered(won ? "Your opponent resigned." : "You resigned.", 15, Style.P.Muted);
        }
        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 12);
        if (bot != "")
        {
            row.AddChild(Style.Primary("Play again", () => { v.BannerClosed = true; RenderTable(); CreateGame(bot); }));
        }
        row.AddChild(Style.Button("View table", () => { v.BannerClosed = true; RenderTable(); }));
        box.AddChild(Style.Expand());
        box.AddChild(row);
        bannerLayer.AddChild(panel);

        if (animate && v.OverFresh)
        {
            panel.Scale = new Vector2(.7f, .7f);
            panel.Modulate = panel.Modulate with { A = 0 };
            panel.Resized += () => panel.PivotOffset = panel.Size / 2;
            var tw = panel.CreateTween().SetParallel();
            tw.TweenProperty(panel, "scale", Vector2.One, .45).SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.Out);
            tw.TweenProperty(panel, "modulate:a", 1f, .25);
            Sfx.Play(won ? "win" : "lose");
            if (won)
            {
                Confetti();
            }
        }
        v.OverFresh = false;
    }

    void Confetti()
    {
        var p = Style.P;
        var c = new CpuParticles2D
        {
            Amount = 140,
            Lifetime = 2.6,
            OneShot = true,
            Explosiveness = .92f,
            Direction = Vector2.Up,
            Spread = 70,
            InitialVelocityMin = 320,
            InitialVelocityMax = 620,
            Gravity = new Vector2(0, 700),
            ScaleAmountMin = 4,
            ScaleAmountMax = 8,
            AngularVelocityMin = -360,
            AngularVelocityMax = 360,
            ColorInitialRamp = new Gradient
            {
                Offsets = new[] { 0f, .25f, .5f, .75f, 1f },
                Colors = new[] { p.Accent, p.Mine, p.Theirs, new Color("#ffffff"), p.Accent },
            },
        };
        fxLayer.AddChild(c);
        var r = bannerLayer.GetGlobalRect();
        c.Position = new Vector2(r.GetCenter().X, r.Position.Y + r.Size.Y * .55f) - fxLayer.GetGlobalRect().Position;
        c.Emitting = true;
        GetTree().CreateTimer(3.5).Timeout += c.QueueFree;
    }

    // ---------------------------------------------------------------
    // Actions

    void TogglePick(uint c)
    {
        if (!picked.Remove(c) && picked.Count < 2)
        {
            picked.Add(c);
        }
        Sfx.Play("card");
        RenderTable();
    }

    void Discard()
    {
        if (selected == null || picked.Count != 2)
        {
            return;
        }
        var a = games[selected].Update?.Legal.FirstOrDefault(a =>
            a.Kind == ActionKind.Discard && a.Cards.All(picked.Contains));
        if (a != null)
        {
            Act(a);
        }
    }

    void ConfirmResign()
    {
        var id = selected;
        var waiting = id != null && games[id].Game.Status == GameStatus.Waiting;
        var d = new ConfirmationDialog
        {
            DialogText = waiting ? "Cancel this game?" : "Resign this game?",
            OkButtonText = waiting ? "Cancel game" : "Resign",
            CancelButtonText = "Keep playing",
        };
        ui.AddChild(d);
        d.Confirmed += () => Send(new ClientMessage { Resign = new Resign { GameId = id } });
        d.VisibilityChanged += () => { if (!d.Visible) d.QueueFree(); };
        d.PopupCentered();
    }

    void SaveScreenshot()
    {
        var img = GetViewport().GetTexture().GetImage();
        var err = img.SavePng(opts.Screenshot);
        GD.Print($"screenshot {opts.Screenshot}: {err}");
        GetTree().Quit();
    }
}
