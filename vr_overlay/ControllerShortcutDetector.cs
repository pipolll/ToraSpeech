namespace ToraSpeechOverlay;

public readonly record struct ControllerButtonsSnapshot(
    bool LeftPrimaryPressed,    // k_EButton_A (Quest Left X)
    bool LeftSecondaryPressed,  // k_EButton_ApplicationMenu (Quest Left Y / Index B / Vive Menu)
    bool LeftGripPressed,
    bool RightPrimaryPressed,   // k_EButton_A (Quest Right A)
    bool RightSecondaryPressed, // k_EButton_ApplicationMenu (Quest Right B / Index B / Vive Menu)
    bool RightGripPressed);

public sealed class ControllerShortcutDetector
{
    private const double DoubleTapWindowSec = 0.42;
    private const double HoldDurationSec = 0.50;

    private bool _prevLeftPrimary;
    private bool _prevLeftSecondary;
    private bool _prevRightPrimary;
    private bool _prevRightSecondary;
    private bool _prevLeftGripPrimary;
    private bool _prevLeftGripSecondary;

    private double _lastLeftPrimaryTapSec = -10.0;
    private double _lastLeftSecondaryTapSec = -10.0;
    private double _lastRightPrimaryTapSec = -10.0;
    private double _lastRightSecondaryTapSec = -10.0;

    private double _leftPrimaryHoldStartSec = -1.0;
    private bool _leftPrimaryHoldFired;

    public void Reset()
    {
        _prevLeftPrimary = false;
        _prevLeftSecondary = false;
        _prevRightPrimary = false;
        _prevRightSecondary = false;
        _prevLeftGripPrimary = false;
        _prevLeftGripSecondary = false;
        _lastLeftPrimaryTapSec = -10.0;
        _lastLeftSecondaryTapSec = -10.0;
        _lastRightPrimaryTapSec = -10.0;
        _lastRightSecondaryTapSec = -10.0;
        _leftPrimaryHoldStartSec = -1.0;
        _leftPrimaryHoldFired = false;
    }

    public bool Update(string shortcutId, ControllerButtonsSnapshot snapshot, double nowSec)
    {
        bool triggered = false;

        bool leftPrimaryDown = snapshot.LeftPrimaryPressed && !_prevLeftPrimary;
        bool leftSecondaryDown = snapshot.LeftSecondaryPressed && !_prevLeftSecondary;
        bool rightPrimaryDown = snapshot.RightPrimaryPressed && !_prevRightPrimary;
        bool rightSecondaryDown = snapshot.RightSecondaryPressed && !_prevRightSecondary;

        bool leftGripPrimaryNow = snapshot.LeftGripPressed && snapshot.LeftPrimaryPressed;
        bool leftGripSecondaryNow = snapshot.LeftGripPressed && snapshot.LeftSecondaryPressed;
        bool leftGripPrimaryDown = leftGripPrimaryNow && !_prevLeftGripPrimary;
        bool leftGripSecondaryDown = leftGripSecondaryNow && !_prevLeftGripSecondary;

        switch (shortcutId)
        {
            case "left_x_double":
                triggered = CheckDoubleTap(leftPrimaryDown, ref _lastLeftPrimaryTapSec, nowSec);
                break;

            case "right_a_double":
                triggered = CheckDoubleTap(rightPrimaryDown, ref _lastRightPrimaryTapSec, nowSec);
                break;

            case "left_y_double":
                triggered = CheckDoubleTap(leftSecondaryDown, ref _lastLeftSecondaryTapSec, nowSec);
                break;

            case "right_b_double":
                triggered = CheckDoubleTap(rightSecondaryDown, ref _lastRightSecondaryTapSec, nowSec);
                break;

            case "left_grip_x":
                triggered = leftGripPrimaryDown;
                break;

            case "left_grip_y":
                triggered = leftGripSecondaryDown;
                break;

            case "left_x_hold":
                if (leftPrimaryDown)
                {
                    _leftPrimaryHoldStartSec = nowSec;
                    _leftPrimaryHoldFired = false;
                }
                else if (snapshot.LeftPrimaryPressed && !_leftPrimaryHoldFired && _leftPrimaryHoldStartSec >= 0)
                {
                    if (nowSec - _leftPrimaryHoldStartSec >= HoldDurationSec)
                    {
                        triggered = true;
                        _leftPrimaryHoldFired = true;
                    }
                }
                else if (!snapshot.LeftPrimaryPressed)
                {
                    _leftPrimaryHoldStartSec = -1.0;
                    _leftPrimaryHoldFired = false;
                }
                break;
        }

        _prevLeftPrimary = snapshot.LeftPrimaryPressed;
        _prevLeftSecondary = snapshot.LeftSecondaryPressed;
        _prevRightPrimary = snapshot.RightPrimaryPressed;
        _prevRightSecondary = snapshot.RightSecondaryPressed;
        _prevLeftGripPrimary = leftGripPrimaryNow;
        _prevLeftGripSecondary = leftGripSecondaryNow;
        return triggered;
    }

    private static bool CheckDoubleTap(bool downEdge, ref double lastTapSec, double nowSec)
    {
        if (!downEdge)
        {
            return false;
        }

        if (nowSec - lastTapSec <= DoubleTapWindowSec)
        {
            lastTapSec = -10.0;
            return true;
        }

        lastTapSec = nowSec;
        return false;
    }
}
