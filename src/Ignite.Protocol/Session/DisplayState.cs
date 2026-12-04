namespace Ignite.Protocol.Session;

/// <summary>
/// Follows the ctrl channel's display state messages to tell when the console shows a blocked
/// screen instead of the picture (docs/protocol/06-ctrl.md#display-state). State A 1 alone hides
/// nothing: it arms the check, and the screen is hidden only when a state B other than 01 FF
/// follows. B 01 FF ends B's part, and A 0 shows the picture again.
/// </summary>
internal sealed class DisplayState
{
    private bool _cannotDisplayA;
    private bool _cannotDisplayB;
    private volatile bool _hidden;

    public bool Hidden => _hidden;

    public void OnStateA(byte state)
    {
        if (state == 1)
        {
            _cannotDisplayA = true;
        }
        else if (state == 0 && !_cannotDisplayB)
        {
            _cannotDisplayA = false;
            _hidden = false;
        }
    }

    /// <param name="displayable">The payload starts with 01 FF.</param>
    public void OnStateB(bool displayable)
    {
        if (_cannotDisplayA && !displayable && !_cannotDisplayB)
        {
            _cannotDisplayB = true;
            _hidden = true;
        }

        if (_cannotDisplayB && displayable)
            _cannotDisplayB = false;
    }
}
