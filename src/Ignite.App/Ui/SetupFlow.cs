namespace Ignite.App.Ui;

internal enum SetupStep
{
    Welcome,
    SignIn,
    Done,
}

/// <summary>
/// Order of the first-run setup steps. Signing in is the only real step: PSN lists the consoles
/// of the account, pairing only makes connections at home faster
/// (docs/architecture.md#one-list-of-consoles) and the default quality suits most networks, so
/// both stay on the home screen and in Settings.
/// </summary>
internal sealed class SetupFlow
{
    public SetupStep Step { get; private set; }

    /// <summary>Leaves the sign-in step as soon as the account is signed in, with no button to press.</summary>
    public void Update(bool signedIn)
    {
        if (Step == SetupStep.SignIn && signedIn)
            Step = SetupStep.Done;
    }

    public void Next()
    {
        if (Step != SetupStep.Done)
            Step++;
    }

    public void Back()
    {
        if (Step == SetupStep.SignIn)
            Step = SetupStep.Welcome;
    }
}
