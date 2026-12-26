using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BambuBar.Core;
using BambuBar.Core.Model;
using BambuBar.Core.Protocol;
using BambuBar.Theme;

namespace BambuBar.AppWindow;

/// <summary>Adding the printers that aren't Bambu Lab's, below the search on the setup page (the Mac's SnapmakerSetup and
/// KobraSetup).</summary>
internal static class OtherPrinters
{
    /// <summary>A Snapmaker U1: its address, and an API key if its Moonraker asks for one.</summary>
    public static FrameworkElement Snapmaker(WindowContext ctx, Action<PrinterConfig, string> add)
    {
        var host = SetupPage.Field(Loc.T("IP address"), "192.168.1.60");
        var name = SetupPage.Field(Loc.T("Name"), Loc.T("Optional"));
        var key = new TextField(Loc.T("API key"), secret: true, width: 280);
        SetupPage.Placeholder(key, Loc.T("Optional"));
        var form = new Form(ctx);
        form.Offer(Loc.T("Add Snapmaker U1"), Loc.T("Finding Printer…"), async () =>
        {
            var address = Address(host.Text);
            if (address.Length == 0)
            {
                host.FocusInput();
                throw new LinkException(LinkException.Kind.Refused, Loc.T("Enter the printer's IP address."));
            }
            var code = key.Text.Trim();
            var config = await MoonrakerClient.Find(address, name.Text.Trim(), code);
            return () => add(config, code);
        });
        host.OnKeys(form.Run);
        key.OnKeys(form.Run);
        return Expander(Loc.T("Add a Snapmaker U1"),
        [
            SetupPage.Labeled(Loc.T("IP address"), host), SetupPage.Labeled(Loc.T("Name"), name), SetupPage.Labeled(Loc.T("API key"), key),
            W.Note(Loc.T("The address is on the printer's screen, in its network settings. Bambu Bar talks to it directly over your network. Leave the API key empty unless you turned on logins in Moonraker.")),
            form.Root,
        ]);
    }

    /// <summary>An Anycubic Kobra X: the login token of the account it belongs to, then which printer.</summary>
    public static FrameworkElement KobraX(WindowContext ctx, Action<PrinterConfig, string> add)
    {
        var token = new TextField(Loc.T("Login token"), secret: true, width: 280);
        var choices = new Stack { Spacing = 8 };
        var form = new Form(ctx);
        form.Offer(Loc.T("Find My Kobra X"), Loc.T("Asking Anycubic…"), async () =>
        {
            choices.Children.Clear();
            var code = token.Text.Trim();
            if (code.Length == 0)
            {
                token.FocusInput();
                throw new LinkException(LinkException.Kind.Refused, Loc.T("Get or paste the login token first."));
            }
            var found = (await new AnycubicCloudClient(code).Printers()).Where(p => ctx.Store.Session(p.Config.Serial) is null).ToList();
            if (found.Count == 0) throw new LinkException(LinkException.Kind.Refused, Loc.T("No new Kobra X in this Anycubic account."));
            if (found.Count == 1) return () => add(found[0].Config, code);
            return () =>
            {
                foreach (var printer in found) choices.Children.Add(W.Button(Loc.F("Add %@", printer.Config.Name), () => add(printer.Config, code)));
            };
        });
        token.OnKeys(form.Run);
        return Expander(Loc.T("Add an Anycubic Kobra X"),
        [
            SetupPage.Labeled(Loc.T("Login token"), token), TokenFinder(token),
            W.Note(Loc.T("Works through your Anycubic account, so the printer stays out of LAN mode. First sign in to **Anycubic Slicer Next** on this PC, quit it and open it once more, so it notes the login. The token gives access to your Anycubic account: it's kept encrypted for your Windows user and only sent to Anycubic. It lasts about three months.")),
            W.Note(Loc.T("Anycubic doesn't publish this service for other apps and could change or block it.")),
            form.Root, choices,
        ]);
    }

    /// <summary>"http://192.168.1.60/" pasted from a browser is an address too.</summary>
    private static string Address(string typed)
    {
        var text = typed.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        return text.TrimEnd('/');
    }

    private static Stack Expander(string title, UIElement[] content)
    {
        var chevron = Icons.Glyph(Icons.ChevronRight, 10, ThemeKeys.TextSecondary);
        chevron.Margin = new Thickness(0, 1, 8, 0);
        var body = new Stack { Spacing = 10, Margin = new Thickness(24, 8, 0, 0), Visibility = Visibility.Collapsed }.With(content);
        var header = new ChromeButton
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { chevron, Ui.Text(title, WRamp.Detail, FontWeights.SemiBold) } },
            Padding = new Thickness(6, 4, 8, 5), HorizontalAlignment = HorizontalAlignment.Left, Expanded = false,
        };
        AutomationProperties.SetName(header, title);
        header.Click += (_, _) =>
        {
            var open = body.Visibility != Visibility.Visible;
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = open ? Icons.ChevronDown : Icons.ChevronRight;
            header.Expanded = open;
        };
        return new Stack { Spacing = 0, Children = { header, body } };
    }

    /// <summary>A button that looks something up, and what came of it.</summary>
    private sealed class Form(WindowContext ctx)
    {
        private readonly Region _problem = new();
        private Func<Task>? _run;
        private bool _busy;

        public Stack Root { get; } = new() { Spacing = 8 };

        public void Run() { if (!_busy && _run is { } run) _ = run(); }

        /// <summary><paramref name="look"/> returns what to do with what it found, or throws why there's nothing.</summary>
        public void Offer(string title, string busyTitle, Func<Task<Action>> look)
        {
            var button = W.Button(title, Run, accent: true);
            var label = (TextBlock)button.Content;
            Root.Children.Add(button);
            Root.Children.Add(_problem.Host);
            _run = async () =>
            {
                _busy = true;
                button.IsEnabled = false;
                label.Text = busyTitle;
                Show("");
                Action? found = null;
                var problem = "";
                try { found = await look(); }
                catch (LinkException e) { problem = e.Message; }
                _busy = false;
                button.IsEnabled = true;
                label.Text = title;
                Show(problem);
                found?.Invoke();
            };
        }

        private void Show(string text) => _problem.Show(text, () =>
        {
            if (text.Length == 0) return null;
            var label = Ui.Paragraph(text, WRamp.Detail);
            label.Foreground = ctx.Ink(Palette.Failed);
            return Announce.WhenShown(label);
        });
    }

    /// <summary>Fills in the login Anycubic Slicer Next left in its log on this PC. Reads it only when pressed.</summary>
    public static Stack TokenFinder(TextField field)
    {
        var note = W.Note("");
        note.Visibility = Visibility.Collapsed;
        var find = W.Button(Loc.T("Get It from Anycubic Slicer Next"), async () =>
        {
            var token = await Task.Run(() => AnycubicCloudClient.TokenFromSlicer());
            if (token is not null) field.Text = token;
            note.Text = token is not null ? Loc.T("Found. The token is filled in.")
                : Loc.T("No login found. Sign in to Anycubic Slicer Next on this PC, quit it and open it once more, then try again.");
            note.Visibility = Visibility.Visible;
            Announce.Changed(note);
        }, small: true);
        return new Stack { Spacing = 4, Children = { find, note } };
    }
}
