using System.Windows;
using System.Windows.Controls;

namespace CouchLauncher.Ui;

/// <summary>
/// Sets up the iPhone widget: the address it posts to, and the TV's power
/// button. For a mouse and keyboard, or the phone remote's touchpad and
/// KEYBOARD, where the address can be pasted.
/// </summary>
sealed class WidgetScreen : Screen
{
    TextBlock note = new(), link = new();
    string said = "";
    bool learning;

    public WidgetScreen(MainWindow host) : base(host) { }

    public override bool CapturesTyping => true;
    public override string Hint => "MOUSE AND KEYBOARD HERE     ESC SAVES AND GOES BACK";

    public override FrameworkElement Build()
    {
        var panel = new StackPanel { Margin = new Thickness(90, 10, 90, 0), Width = 1200, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Line("IPHONE WIDGET", 26, 0.6, bold: true));

        panel.Children.Add(Line("ADDRESS", 22, 0.7));
        panel.Children.Add(Crt.Input(Host.Config.WidgetAddress, value => Host.Config.WidgetAddress = value.Trim()));
        panel.Children.Add(Line("Click the box, then paste the widget's address from the phone remote's KEYBOARD. " +
                                "Keep it to yourself: whoever has it can press the widget's buttons. Empty turns the widget off.", 20, 0.6));

        var connect = new WrapPanel();
        connect.Children.Add(Crt.Button("CONNECT", Save));
        link = Crt.Text("", 24, bold: true);
        link.VerticalAlignment = VerticalAlignment.Center;
        link.Margin = new Thickness(0, 0, 0, 14);
        connect.Children.Add(link);
        panel.Children.Add(connect);

        panel.Children.Add(Line("TV POWER (RM MINI)", 22, 0.7));
        bool learned = Host.Config.TvPowerCode.Length > 0;
        var buttons = new WrapPanel();
        buttons.Children.Add(Crt.Button(learned ? "LEARN AGAIN" : "LEARN THE TV'S POWER BUTTON", Learn, enabled: !learning));
        buttons.Children.Add(Crt.Button("TEST", Test, enabled: learned && !learning));
        buttons.Children.Add(Crt.Button("DONE", Done, selected: true));
        panel.Children.Add(buttons);

        note = Line(said, 24, 1, bold: true);
        panel.Children.Add(note);
        Tick();
        return panel;
    }

    public override void Tick() => link.Text =
        WidgetLink.Linked ? "● LISTENING"
        : Host.Config.WidgetAddress.Length == 0 ? "○ OFF"
        : !WidgetLink.ValidAddress(Host.Config.WidgetAddress) ? "○ THAT ADDRESS LOOKS WRONG"
        : "◌ NOT CONNECTED";

    public override void OnNav(Nav nav)
    {
        if (nav == Nav.Back) Done();
    }

    public override void OnLeave() => Save();

    void Done() => Host.ShowScreen(new SettingsScreen(Host, advanced: true, select: 2));

    void Save()
    {
        Host.Config.Save();
        WidgetLink.Apply(Host.Config);
    }

    void Say(string text)
    {
        said = text;
        note.Text = text;
    }

    async void Learn()
    {
        if (learning) return;
        learning = true;
        Host.RebuildScreen();
        var (code, result) = await WidgetLink.LearnTvAsync(progress => Dispatch(() => Say(progress)));
        learning = false;
        if (code != null)
        {
            Host.Config.TvPowerCode = code;
            Save();
        }
        said = result;
        Refresh();
    }

    async void Test()
    {
        Save();
        Say("SENDING…");
        Say(await WidgetLink.TvPowerAsync());
    }

    /// <summary>Redraw, unless you've left for another screen meanwhile.</summary>
    void Refresh()
    {
        if (Host.Showing(this)) Host.RebuildScreen();
    }

    void Dispatch(Action action) => Host.Dispatcher.Invoke(action);

    static TextBlock Line(string text, double size, double alpha, bool bold = false)
    {
        var line = Crt.Text(text, size, alpha, bold);
        line.TextWrapping = TextWrapping.Wrap;
        line.Margin = new Thickness(0, 12, 0, 12);
        return line;
    }
}
