using System.Numerics;
using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

/// <summary>First-run setup: a welcome with one button that opens the PSN sign-in, the sign-in, and the consoles it found.</summary>
internal sealed class SetupScreen
{
    private const string Column = "setup";
    private const float ButtonWidth = 300;

    private readonly AppServices _services;
    private readonly SignInPanel _signIn;
    private SetupFlow _flow = new();

    public SetupScreen(AppServices services, SignInPanel signIn)
    {
        _services = services;
        _signIn = signIn;
    }

    public event Action? Finished;

    public void Restart() => _flow = new SetupFlow();

    public void Draw()
    {
        _flow.Update(_services.Account.AccountId is not null);
        Widgets.BeginCenteredColumn(Column, 520);
        switch (_flow.Step)
        {
            case SetupStep.Welcome:
                DrawWelcome();
                break;
            case SetupStep.SignIn:
                DrawSignIn();
                break;
            default:
                DrawDone();
                break;
        }

        Widgets.EndCenteredColumn(Column);
    }

    /// <summary>Lists what PSN found, for example "Found PS5-838 on your PlayStation account."</summary>
    internal static string DescribeFound(IReadOnlyList<string> names) => names.Count switch
    {
        1 => $"Found {names[0]} on your PlayStation account.",
        2 => $"Found {names[0]} and {names[1]} on your PlayStation account.",
        _ => $"Found {names.Count} consoles on your PlayStation account.",
    };

    private void DrawWelcome()
    {
        Logo.Draw(84, centered: true);
        Widgets.Space(20);
        Widgets.Centered("Play your PS5 on this computer", Theme.TitleSize, bold: true);
        Widgets.Space(4);
        Widgets.CenteredParagraph("Sign in with your PlayStation account and your consoles show up here, ready to play.", 400);
        Widgets.Space(28);

        CenterNext(Theme.Dp(ButtonWidth));
        if (Widgets.Button($"Sign in with PlayStation  {Icons.ExternalLink}", ButtonKind.Primary, Theme.Dp(ButtonWidth)))
        {
            if (_services.Account.AccountId is null)
                _signIn.Begin();
            _flow.Next();
        }

        CenterNext(Theme.Dp(ButtonWidth));
        if (Widgets.Button("Set up later", ButtonKind.Ghost, Theme.Dp(ButtonWidth)))
            Finish();
        Widgets.Space(24);
        Widgets.CenteredParagraph("You sign in on PlayStation's website, so Ignite never sees your password.", 360, Theme.SmallSize, Theme.TextFaint);
    }

    private void DrawSignIn()
    {
        Widgets.Title("Finish signing in");
        Widgets.Space(2);
        Widgets.Muted("Two quick steps in your browser.");
        Widgets.Space(20);
        Widgets.BeginCard("sign-in");
        if (_signIn.Waiting)
            _signIn.DrawWaiting();
        else if (Widgets.Button($"Open the sign-in page  {Icons.ExternalLink}", ButtonKind.Primary))
            _signIn.Begin();
        Widgets.EndCard();
        Widgets.Space(16);
        if (Widgets.Button($"{Icons.ArrowLeft}  Back", ButtonKind.Ghost, small: true))
        {
            _signIn.Cancel();
            _flow.Back();
        }
    }

    private void DrawDone()
    {
        var size = Theme.Dp(56);
        CenterNext(size);
        var center = ImGui.GetCursorScreenPos() + new Vector2(size / 2);
        ImGui.Dummy(new Vector2(size));
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircleFilled(center, size / 2, Theme.U32(Theme.WithAlpha(Theme.Success, 0.12f)), 48);
        Widgets.DrawCentered(drawList, Theme.Regular, 26, center, Theme.Success, Icons.Check);

        Widgets.Space(20);
        Widgets.Centered("You're all set", Theme.TitleSize, bold: true);
        Widgets.Space(4);
        var online = _services.Online;
        if (online.Consoles.Count > 0)
            Widgets.CenteredParagraph(DescribeFound([.. online.Consoles.Select(c => c.Name)]), 400);
        else if (online.Loading)
            Widgets.Progress("Looking for your consoles...", centered: true);
        else if (_services.Consoles.Consoles.Count > 0)
            Widgets.CenteredParagraph("Your consoles are waiting on the home screen.", 400);
        else
            Widgets.CenteredParagraph("No PS5 is linked to this account yet. You can pair one on this network from the home screen.", 400);
        Widgets.Space(28);

        CenterNext(Theme.Dp(ButtonWidth));
        if (Widgets.Button("Start playing", ButtonKind.Primary, Theme.Dp(ButtonWidth)))
            Finish();
    }

    private void Finish()
    {
        _signIn.Cancel();
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        Finished?.Invoke();
    }

    private static void CenterNext(float width) =>
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2));
}
