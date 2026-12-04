using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

/// <summary>Pairs another console from the launcher, signing in first when needed.</summary>
internal sealed class PairScreen
{
    private readonly AppServices _services;
    private readonly SignInPanel _signIn;
    private readonly PairingPanel _pairing;

    public PairScreen(AppServices services, SignInPanel signIn, PairingPanel pairing)
    {
        _services = services;
        _signIn = signIn;
        _pairing = pairing;
    }

    public event Action? BackRequested;

    public void Draw()
    {
        Widgets.BeginColumn("pair", 640);
        Widgets.Space(12);
        if (Widgets.IconButton(Icons.ArrowLeft, "back", "Back to your consoles (Esc)", 36))
            BackRequested?.Invoke();
        ImGui.SameLine(0, Theme.Dp(10));
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Theme.Dp(1));
        Widgets.Title("Pair a console");
        Widgets.Space(2);
        Widgets.Muted("A paired console connects faster at home and turns on without PlayStation Network.", Theme.SmallSize);
        Widgets.Space(16);

        if (_services.Account.AccountId is null)
        {
            Widgets.BeginCard("sign-in", padding: Theme.Dp(20, 16));
            if (_signIn.Waiting)
            {
                Widgets.Text("Finish signing in", bold: true);
                Widgets.Space(6);
                _signIn.DrawWaiting();
            }
            else
            {
                var signIn = $"Sign in  {Icons.ExternalLink}";
                if (Widgets.Row("Sign in first", "Pairing needs your PlayStation Network account.", Widgets.ButtonWidth(signIn, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(signIn, ButtonKind.Primary, small: true)))
                    _signIn.Begin();
            }

            Widgets.EndCard();
            Widgets.Space(12);
        }

        Widgets.BeginCard("pairing");
        _pairing.Draw();
        if (_pairing.PairedName is not null && Widgets.Button("Go to your consoles", ButtonKind.Primary))
            BackRequested?.Invoke();
        Widgets.EndCard();
        Widgets.Space(32);
        Widgets.EndColumn();
    }
}
