using Cribbage.Protocol;
using Cribbage.Ui;
using Godot;

namespace Cribbage;

// The sign-in screen. There are no passwords: people sign in with a code
// mailed to them, or by approving this computer from a device where they
// are signed in (the web client, which can use passkeys). An address with
// no account gets a code that creates one: once it is entered, the server
// asks for a username (NeedsUsername). The links in those emails open in
// a web browser, so here the code is the way.
public partial class Main
{
    enum LoginStage { Start, Code, Username, Device }

    LoginStage loginStage = LoginStage.Start;
    // Bumped on every change of stage, so a reply to a request made on an
    // earlier stage (after Back, say) is ignored.
    int loginSeq;

    // Waiting for an emailed code: the challenge it goes with, when it
    // expires (Now), and how to ask for it again.
    string codeChallenge = "";
    uint codeLength = 8;
    double codeExpires;
    string codeName = ""; // the username or email it was asked for
    // A code that creates an account, waiting for its username.
    string newCode = "", newEmail = "";

    // Waiting for another device to approve this one.
    DeviceCode? device;
    double deviceExpires;
    bool deviceExpired;

    Control startPane = null!, usernamePane = null!, codePane = null!, devicePane = null!;
    LineEdit regUser = null!, regNick = null!, signInCode = null!;
    Label usernameIntro = null!, codeIntro = null!, codeTimer = null!, deviceCodeLabel = null!, deviceUrl = null!, deviceStatus = null!, deviceTimer = null!;
    Button codeSubmit = null!, deviceOpen = null!, deviceRestart = null!;
    int lastTick = -1;

    Control BuildLogin()
    {
        var shade = new ColorRect { Color = Style.P.Page with { A = 0.94f } };
        var center = new CenterContainer();
        shade.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(400, 0) };
        center.AddChild(panel);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 10);
        panel.AddChild(box);
        box.AddChild(Style.Label("♠ Cribbage", 32, Style.P.Accent));

        startPane = Pane(box);
        codePane = Pane(box);
        usernamePane = Pane(box);
        devicePane = Pane(box);
        BuildStart((VBoxContainer)startPane);
        BuildCode((VBoxContainer)codePane);
        BuildUsername((VBoxContainer)usernamePane);
        BuildDevice((VBoxContainer)devicePane);

        loginError = Wrapped("", 14, Style.P.Theirs);
        box.AddChild(loginError);
        box.AddChild(Links());
        RenderLogin();
        return shade;
    }

    static VBoxContainer Pane(VBoxContainer parent)
    {
        var p = new VBoxContainer();
        p.AddThemeConstantOverride("separation", 10);
        parent.AddChild(p);
        return p;
    }

    static LineEdit LoginField(VBoxContainer box, string label, string placeholder = "")
    {
        box.AddChild(Style.Label(label, 14, Style.P.Muted));
        var e = new LineEdit { PlaceholderText = placeholder, MaxLength = 254 };
        box.AddChild(e);
        return e;
    }

    // LockIcon draws a closed padlock in white, for the theme to tint.
    static ImageTexture LockIcon()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='20' height='20' viewBox='0 0 20 20'>" +
            "<path d='M6 9V6a4 4 0 0 1 8 0v3' fill='none' stroke='#fff' stroke-width='2'/>" +
            "<rect x='4' y='9' width='12' height='9' rx='2' fill='#fff'/></svg>";
        var img = new Image();
        img.LoadSvgFromString(svg);
        return ImageTexture.CreateFromImage(img);
    }

    static HBoxContainer Row(VBoxContainer box, params Control[] items)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        foreach (var c in items)
        {
            row.AddChild(c);
        }
        box.AddChild(row);
        return row;
    }

    void BuildStart(VBoxContainer box)
    {
        box.AddChild(Wrapped("Enter your email and we'll send you a code. New players too.", 15, Style.P.Muted));
        box.AddChild(Style.Label("Server", 14, Style.P.Muted));
        serverEdit = new LineEdit
        {
            PlaceholderText = "server address, e.g. api.example.com",
            MaxLength = 254,
            Text = settings.Server,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        serverEdit.TextSubmitted += _ => ChangeServer();
        serverEdit.FocusExited += () => ChangeServer();
        serverUnlock = new Button { Icon = LockIcon(), Flat = true, TooltipText = "Unlock to change the server" };
        serverUnlock.AddThemeColorOverride("icon_normal_color", Style.P.Muted);
        serverUnlock.AddThemeColorOverride("icon_hover_color", Style.P.Ink);
        serverUnlock.Pressed += () =>
        {
            LockServer(false);
            serverEdit.GrabFocus();
        };
        Row(box, serverEdit, serverUnlock);
        LockServer(conn is { IsOpen: true });
        userEdit = LoginField(box, "Email (or username)");
        userEdit.Text = settings.LastUser;
        userEdit.TextSubmitted += _ => RequestCode();
        Row(box, Style.Primary("Email me a code", RequestCode));
        box.AddChild(Style.Label("or", 14, Style.P.Muted));
        Row(box, Style.Button("Sign in with browser", StartDevice));
        box.AddChild(Wrapped("Approve this computer from a phone or computer where you're signed in to Cribbage.", 13, Style.P.Muted));
    }

    void BuildUsername(VBoxContainer box)
    {
        box.AddChild(Style.Label("Create your account", 20));
        usernameIntro = Wrapped("", 14);
        box.AddChild(usernameIntro);
        regUser = LoginField(box, "Username", "used to sign in and to invite you");
        regNick = LoginField(box, "Nickname (optional)", "shown to other players");
        regUser.TextSubmitted += _ => regNick.GrabFocus();
        regNick.TextSubmitted += _ => CreateAccount();
        Row(box, Style.Primary("Create account", CreateAccount), Style.Button("Back", () => SetLoginStage(LoginStage.Start)));
    }

    void BuildCode(VBoxContainer box)
    {
        box.AddChild(Style.Label("Check your email", 20));
        codeIntro = Wrapped("", 14);
        box.AddChild(codeIntro);
        box.AddChild(Wrapped("The email also has a link, but it signs in a web browser, not this app.", 13, Style.P.Muted));
        signInCode = new LineEdit { PlaceholderText = "1234 5678", MaxLength = 24, Alignment = HorizontalAlignment.Center };
        signInCode.AddThemeFontSizeOverride("font_size", 24);
        signInCode.TextSubmitted += _ => EnterCode();
        box.AddChild(signInCode);
        codeTimer = Style.Label("", 13, Style.P.Muted);
        box.AddChild(codeTimer);
        codeSubmit = Style.Primary("Sign in", EnterCode);
        Row(box, codeSubmit, Style.Button("Send again", SendCodeAgain), Style.Button("Back", CodeBack));
    }

    void BuildDevice(VBoxContainer box)
    {
        box.AddChild(Style.Label("Sign in with browser", 20));
        box.AddChild(Wrapped("Open the link on a phone or computer where you're signed in to Cribbage, and approve this code.", 14));
        deviceCodeLabel = Style.Label("", 40, Style.P.Accent);
        deviceCodeLabel.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(deviceCodeLabel);
        deviceUrl = Wrapped("", 13, Style.P.Muted);
        deviceUrl.AutowrapMode = TextServer.AutowrapMode.Arbitrary;
        deviceUrl.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(deviceUrl);
        deviceStatus = Wrapped("", 14);
        box.AddChild(deviceStatus);
        deviceTimer = Style.Label("", 13, Style.P.Muted);
        box.AddChild(deviceTimer);
        deviceOpen = Style.Primary("Open link", () => { if (device is { } d && IsWebUrl(d.Url)) OS.ShellOpen(d.Url); });
        deviceRestart = Style.Button("New code", StartDevice);
        Row(box, deviceOpen, deviceRestart, Style.Button("Back", () => SetLoginStage(LoginStage.Start)));
    }

    void SetLoginStage(LoginStage stage)
    {
        loginSeq++;
        loginStage = stage;
        if (stage != LoginStage.Device)
        {
            device = null;
        }
        LoginMessage("");
        RenderLogin();
        FocusLogin();
    }

    // ResetLogin forgets a sign-in in progress, once signed in.
    void ResetLogin()
    {
        codeChallenge = "";
        newCode = newEmail = "";
        device = null;
        loginSeq++;
        loginStage = LoginStage.Start;
        RenderLogin();
    }

    void RenderLogin()
    {
        startPane.Visible = loginStage == LoginStage.Start;
        usernamePane.Visible = loginStage == LoginStage.Username;
        codePane.Visible = loginStage == LoginStage.Code;
        devicePane.Visible = loginStage == LoginStage.Device;
        // "an 8-digit code", "a 6-digit code"
        var digits = (codeLength is 8 or 11 or 18 ? "an " : "a ") + $"{codeLength}-digit code";
        codeIntro.Text = codeName.Contains('@')
            ? $"We've emailed {digits} to {codeName}. Enter it here. New to Cribbage? The same code creates your account."
            : $"If “{codeName}” has an account, we've emailed it {digits}. Enter it here. (New here? Go back and enter your email address instead.)";
        usernameIntro.Text = $"Your account will use {newEmail}. Choose a username: other players see your nickname.";
        deviceCodeLabel.Text = device?.Code ?? "";
        deviceUrl.Text = device?.Url ?? "";
        deviceUrl.Visible = deviceOpen.Visible = device is { Url: not "" } && !deviceExpired;
        deviceRestart.Visible = deviceExpired;
        if (device == null && !deviceExpired)
        {
            deviceStatus.Text = "Getting a code…";
        }
        lastTick = -1;
        LoginTick();
    }

    void FocusLogin()
    {
        if (!loginShown)
        {
            return;
        }
        switch (loginStage)
        {
            case LoginStage.Start:
                userEdit.GrabFocus();
                break;
            case LoginStage.Username:
                regUser.GrabFocus();
                break;
            case LoginStage.Code:
                signInCode.GrabFocus();
                break;
        }
    }

    // LoginTick counts down the code's and the device code's lifetimes.
    void LoginTick()
    {
        if (!loginShown && lastTick >= 0)
        {
            return;
        }
        var now = (int)Now;
        if (now == lastTick)
        {
            return;
        }
        lastTick = now;
        if (loginStage == LoginStage.Code)
        {
            var left = codeExpires - Now;
            codeTimer.Text = left > 0 ? $"The code expires in {Countdown(left)}." : "This code has expired. Choose Send again for a new one.";
        }
        if (loginStage == LoginStage.Device && device != null)
        {
            var left = deviceExpires - Now;
            if (left <= 0 && !deviceExpired)
            {
                DeviceExpired();
                return;
            }
            deviceTimer.Text = deviceExpired ? "" : $"The code expires in {Countdown(left)}.";
        }
        else
        {
            deviceTimer.Text = "";
        }
    }

    static string Countdown(double seconds)
    {
        var s = (int)System.Math.Ceiling(seconds);
        return s >= 120 ? $"{(s + 59) / 60} minutes" : $"{s / 60}:{s % 60:00}";
    }

    // LoginRequest sends m if connected, saying so if not; onReply runs
    // only while the stage it was sent from is current.
    bool LoginRequest(ClientMessage m, System.Func<ServerMessage, bool> onReply)
    {
        if (ChangeServer())
        {
            return false; // checking a new server; the message says so
        }
        if (conn is not { IsOpen: true })
        {
            LoginMessage(upgradeMessage != "" ? upgradeMessage : $"Not connected yet: {statusText}");
            return false;
        }
        var seq = loginSeq;
        var sent = Request(m, r => r.AuthOk == null && (seq != loginSeq || onReply(r)));
        if (sent == 0)
        {
            LoginMessage("Not connected yet…");
            return false;
        }
        return true;
    }

    // ---------------------------------------------------------------
    // Signing in, or creating an account, with an emailed code

    void RequestCode()
    {
        var name = userEdit.Text.Trim();
        if (name == "")
        {
            LoginMessage("Enter your username or email address.");
            userEdit.GrabFocus();
            return;
        }
        LoginMessage("Sending…", ok: true);
        LoginRequest(new ClientMessage { RequestSignIn = new RequestSignIn { Name = name } }, m =>
        {
            if (m.SignInStarted == null)
            {
                LoginMessage(m.Error?.Message ?? "Something went wrong; try again.");
                return true;
            }
            settings.LastUser = name;
            codeName = name;
            CodeStarted(m.SignInStarted);
            return true;
        });
    }

    void CodeStarted(SignInStarted s)
    {
        codeChallenge = s.Challenge;
        codeLength = s.CodeLength > 0 ? s.CodeLength : 8;
        codeExpires = Now + s.ExpiresIn;
        signInCode.Text = "";
        SetLoginStage(LoginStage.Code);
    }

    void SendCodeAgain()
    {
        var msg = new ClientMessage { RequestSignIn = new RequestSignIn { Name = codeName } };
        LoginMessage("Sending…", ok: true);
        LoginRequest(msg, m =>
        {
            if (m.SignInStarted == null)
            {
                LoginMessage(m.Error?.Message ?? "Something went wrong; try again.");
                return true;
            }
            codeChallenge = m.SignInStarted.Challenge;
            codeExpires = Now + m.SignInStarted.ExpiresIn;
            LoginMessage("We've sent the code again.", ok: true);
            lastTick = -1;
            LoginTick();
            signInCode.GrabFocus();
            return true;
        });
    }

    void CodeBack() => SetLoginStage(LoginStage.Start);

    void EnterCode()
    {
        var code = signInCode.Text.Trim();
        if (code == "")
        {
            LoginMessage("Enter the code from the email.");
            return;
        }
        LoginMessage("Checking…", ok: true);
        LoginRequest(new ClientMessage { EnterCode = new EnterCode { Challenge = codeChallenge, Code = code } }, m =>
        {
            if (m.NeedsUsername != null)
            {
                // The code creates an account: it stays good until named.
                newCode = code;
                newEmail = m.NeedsUsername.Email;
                regUser.Text = regNick.Text = "";
                SetLoginStage(LoginStage.Username);
                return true;
            }
            var e = m.Error;
            if (e == null)
            {
                return false;
            }
            if (e.Code == ErrorCode.NotFound)
            {
                // Expired, or too many wrong codes: only a new one helps.
                CodeBack();
                LoginMessage("That code has expired or had too many wrong tries. Ask for a new one.");
                return true;
            }
            LoginMessage(e.Code == ErrorCode.InvalidCredentials ? "That code is wrong. Check it and try again." : e.Message);
            signInCode.SelectAll();
            signInCode.GrabFocus();
            return true;
        });
    }

    // CreateAccount sends the new-account code again with the chosen
    // username; AuthOk signs in as usual.
    void CreateAccount()
    {
        var username = regUser.Text.Trim();
        if (username == "")
        {
            LoginMessage("Choose a username.");
            regUser.GrabFocus();
            return;
        }
        LoginMessage("Creating your account…", ok: true);
        var enter = new EnterCode { Challenge = codeChallenge, Code = newCode, Username = username, Nickname = regNick.Text.Trim() };
        LoginRequest(new ClientMessage { EnterCode = enter }, m =>
        {
            var e = m.Error;
            if (e == null)
            {
                return false;
            }
            if (e.Code == ErrorCode.NotFound)
            {
                SetLoginStage(LoginStage.Start);
                LoginMessage("That code has expired. Enter your email again for a new one.");
                return true;
            }
            LoginMessage(e.Code == ErrorCode.UsernameTaken ? "That username is taken. Try another." : e.Message);
            regUser.SelectAll();
            regUser.GrabFocus();
            return true;
        });
    }

    // ---------------------------------------------------------------
    // Signing in by approval from another device

    void StartDevice()
    {
        deviceExpired = false;
        SetLoginStage(LoginStage.Device);
        if (!LoginRequest(new ClientMessage { StartDeviceSignIn = new StartDeviceSignIn() }, m =>
        {
            if (m.DeviceCode == null)
            {
                deviceStatus.Text = "";
                LoginMessage(m.Error?.Message ?? "Something went wrong; try again.");
                deviceExpired = true; // offer to start again
                RenderLogin();
                return true;
            }
            device = m.DeviceCode;
            deviceExpires = Now + device.ExpiresIn;
            deviceStatus.Text = "Waiting for approval…";
            RenderLogin();
            // Open the approval page, except when only taking screenshots.
            if (IsWebUrl(device.Url) && opts.Show == "" && opts.Screenshot == "")
            {
                OS.ShellOpen(device.Url);
            }
            ClaimDevice();
            return true;
        }))
        {
            deviceStatus.Text = "";
            deviceExpired = true;
            RenderLogin();
        }
    }

    // ClaimDevice asks to be signed in as whoever approved the code: until
    // someone does, the server waits and sends DeviceApproved.
    void ClaimDevice()
    {
        if (device == null || deviceExpired)
        {
            return;
        }
        LoginRequest(new ClientMessage { ClaimDeviceSignIn = new ClaimDeviceSignIn { Challenge = device.Challenge } }, m =>
        {
            if (m.Ack != null)
            {
                return true; // waiting for approval
            }
            if (m.Error is { Code: ErrorCode.NotFound })
            {
                DeviceExpired();
                return true;
            }
            if (m.Error != null)
            {
                LoginMessage(m.Error.Message);
                return true;
            }
            return false;
        });
    }

    void OnDeviceApproved()
    {
        if (loginStage == LoginStage.Device && device != null)
        {
            deviceStatus.Text = "Approved. Signing in…";
            ClaimDevice();
        }
    }

    void DeviceExpired()
    {
        deviceExpired = true;
        deviceStatus.Text = "This code has expired. Choose New code to start again.";
        RenderLogin();
    }

    // ResumeLogin carries on a sign-in after reconnecting: the server
    // forgets which connection was waiting for approval.
    void ResumeLogin()
    {
        if (loginStage == LoginStage.Device && device != null && !deviceExpired)
        {
            ClaimDevice();
        }
    }
}
