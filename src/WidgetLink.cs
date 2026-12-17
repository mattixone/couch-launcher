using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace CouchLauncher;

/// <summary>
/// Listens for button presses from the iPhone Home Screen widget.
///
/// Widgets can only reach https addresses on the internet, so they can't talk
/// to the phone remote on the home network. Instead the widget posts a
/// button's name to an unlisted ntfy.sh address, and this keeps a connection
/// open to that address (outgoing only, so nothing on the router changes).
///
/// Only the names in <see cref="Buttons"/> do anything. Whoever learns the
/// address can press those and nothing else: no typing, unlocking, arbitrary
/// keys or PC power.
/// </summary>
static class WidgetLink
{
    /// <summary>Widget button -> the same messages the phone remote sends, and how many times.</summary>
    static readonly Dictionary<string, (string Message, int Times)> Buttons = new()
    {
        ["play"] = ("""{"t":"media","k":"PLAY_PAUSE"}""", 1),
        // Three steps a tap (6%), since a widget button can't be held down.
        ["volup"] = ("""{"t":"media","k":"VOLUME_INCREMENT"}""", 3),
        ["voldown"] = ("""{"t":"media","k":"VOLUME_DECREMENT"}""", 3),
        ["mute"] = ("""{"t":"media","k":"MUTE"}""", 1),
        ["home"] = ("""{"t":"key","k":["CONTROL","ALT","SHIFT","H"]}""", 1),
        ["back10"] = ("""{"t":"key","k":["J"]}""", 1),
        ["ahead10"] = ("""{"t":"key","k":["L"]}""", 1),
        ["subs"] = ("""{"t":"key","k":["C"]}""", 1),
        ["full"] = ("""{"t":"key","k":["F"]}""", 1),
    };
    const string TvButton = "tv";

    /// <summary>ntfy says hello every 45 seconds; quiet for longer means the connection died.</summary>
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(100);

    /// <summary>A press that took longer than this to arrive is too late to be wanted.</summary>
    static readonly TimeSpan TooLate = TimeSpan.FromSeconds(20);

    static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public static string Server { get; set; } = "https://ntfy.sh";
    /// <summary>Runs one message, as for the phone remote; returns an error or null.</summary>
    public static Func<JsonElement, string?> Handler { get; set; } = _ => null;
    public static bool Linked { get; private set; }

    static string address = "";
    static string tvCode = "";
    static CancellationTokenSource? running;
    static Broadlink? rm;
    static readonly SemaphoreSlim RmGate = new(1, 1);

    /// <summary>Start, stop or move to match the config. Safe to call repeatedly.</summary>
    public static void Apply(LauncherConfig config)
    {
        tvCode = config.TvPowerCode.Trim();
        var wanted = config.WidgetAddress.Trim();
        if (wanted == address && (running != null || wanted.Length == 0)) return;
        Stop();
        address = wanted;
        if (wanted.Length == 0) return;
        if (!ValidAddress(wanted))
        {
            Log.Write("widget: the address isn't valid, not listening");
            return;
        }
        running = new CancellationTokenSource();
        var stop = running.Token;
        _ = Task.Run(() => ListenAsync(wanted, stop));
    }

    public static void Stop()
    {
        running?.Cancel();
        running = null;
        Linked = false;
        address = "";
    }

    /// <summary>ntfy's own rule for names, and long enough that nobody guesses it.</summary>
    public static bool ValidAddress(string text) =>
        text.Length is >= 20 and <= 64 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    static async Task ListenAsync(string topic, CancellationToken stop)
    {
        int wait = 2;
        bool loggedFailure = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
                quiet.CancelAfter(Silence);
                using var response = await Http.GetAsync($"{Server}/{topic}/json", HttpCompletionOption.ResponseHeadersRead, quiet.Token);
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(quiet.Token));
                while (await reader.ReadLineAsync(quiet.Token) is { } line)
                {
                    quiet.CancelAfter(Silence);
                    if (!Linked)
                    {
                        Linked = true;
                        wait = 2;
                        loggedFailure = false;
                        Log.Write("widget: listening");
                    }
                    Receive(line);
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                // Wi-Fi gone, PC just woke, ntfy restarting. Say so once, keep trying.
                if (!stop.IsCancellationRequested && !loggedFailure)
                {
                    loggedFailure = true;
                    Log.Write("widget: link lost, retrying: " + e.Message);
                }
            }
            catch (Exception e)
            {
                Log.Write("widget: " + e.Message);
            }
            if (stop.IsCancellationRequested) return;
            Linked = false;
            try { await Task.Delay(TimeSpan.FromSeconds(wait), stop); } catch (OperationCanceledException) { return; }
            wait = Math.Min(wait * 2, 60);
        }
    }

    static void Receive(string line)
    {
        string button;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.GetProperty("event").GetString() != "message") return;
            button = root.GetProperty("message").GetString() ?? "";
            var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("time").GetInt64());
            if (age > TooLate)
            {
                Log.Write($"widget: ignored a press from {age.TotalSeconds:0}s ago (if that's wrong, check this PC's clock)");
                return;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            return;
        }
        Press(button);
    }

    static void Press(string button)
    {
        if (button == TvButton)
        {
            _ = TvPowerAsync();
            return;
        }
        if (!Buttons.TryGetValue(button, out var press)) return;
        try
        {
            using var message = JsonDocument.Parse(press.Message);
            for (int i = 0; i < press.Times; i++)
                if (Handler(message.RootElement) is { } error) Log.Write($"widget: {button}: {error}");
        }
        catch (Exception e)
        {
            Log.Write($"widget: {button} failed: {e.Message}");
        }
    }

    // ------------------------------------------------------------ TV power

    /// <summary>Sends the TV's power button through the RM mini. Returns what happened, for the settings screen.</summary>
    public static async Task<string> TvPowerAsync()
    {
        if (tvCode.Length == 0) return Say("NO TV BUTTON LEARNED YET");
        await RmGate.WaitAsync();
        try
        {
            var code = Convert.FromHexString(tvCode);
            for (int attempt = 0; ; attempt++)
            {
                rm ??= await Broadlink.FindAsync(WebRemote.LanAddresses());
                if (rm == null) return Say("CAN'T FIND THE RM MINI ON THIS NETWORK");
                try
                {
                    await rm.SendAsync(code);
                    return Say("SENT TO THE TV");
                }
                catch (BroadlinkException e) when (e.Code != BroadlinkException.NoAnswer && attempt == 0)
                {
                    rm = null; // it restarted and forgot us: sign in again
                }
            }
        }
        catch (Exception e)
        {
            rm = null;
            return Say("RM MINI: " + e.Message.ToUpperInvariant());
        }
        finally
        {
            RmGate.Release();
        }
    }

    /// <summary>Learns a button off the TV's remote. The code as hex, or null with a reason.</summary>
    public static async Task<(string? Code, string Note)> LearnTvAsync(Action<string> progress)
    {
        await RmGate.WaitAsync();
        try
        {
            progress("LOOKING FOR THE RM MINI…");
            rm = await Broadlink.FindAsync(WebRemote.LanAddresses());
            if (rm == null) return (null, Say("CAN'T FIND THE RM MINI ON THIS NETWORK"));
            progress("POINT THE TV'S REMOTE AT THE RM MINI AND PRESS POWER ONCE");
            var code = await rm.LearnAsync(TimeSpan.FromSeconds(25));
            return code == null
                ? (null, Say("DIDN'T HEAR A BUTTON. TRY AGAIN, CLOSER"))
                : (Convert.ToHexString(code), Say("LEARNED. PRESS TEST TO TRY IT"));
        }
        catch (Exception e)
        {
            rm = null;
            return (null, Say("RM MINI: " + e.Message.ToUpperInvariant()));
        }
        finally
        {
            RmGate.Release();
        }
    }

    static string Say(string what)
    {
        Log.Write("widget: tv: " + what);
        return what;
    }
}
