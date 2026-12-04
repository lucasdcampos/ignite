namespace Ignite.App.Ui;

internal enum SetupStep
{
    Welcome,
    SignIn,
    Pair,
    Quality,
    Done,
}

/// <summary>Order and gating of the first-run setup steps.</summary>
internal sealed class SetupFlow
{
    public SetupStep Step { get; private set; }

    /// <summary>
    /// Signing in is required. Pairing is optional: PSN lists the consoles of the account, and
    /// pairing only makes connections at home faster (docs/architecture.md#one-list-of-consoles).
    /// </summary>
    public bool CanContinue(bool signedIn) => Step switch
    {
        SetupStep.SignIn => signedIn,
        SetupStep.Done => false,
        _ => true,
    };

    public void Next()
    {
        if (Step != SetupStep.Done)
            Step++;
    }

    public void Back()
    {
        if (Step is not SetupStep.Welcome and not SetupStep.Done)
            Step--;
    }
}
