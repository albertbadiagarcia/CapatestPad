namespace Capatest.Pad
{
    public enum ConnectionStatus
    {
        Disconnected,
        Reconnecting,
        Connected,
        UnableToReconnect
    }

    public enum Counters_Mode
    {
        All_Counting,
        All_Frequency,
        First_Counting,
        First_Frequency,
        Second_Counting,
        Second_Frequency,
        Third_Counting,
        Third_Frequency,
        Fourth_Counting,
        Fourth_Frequency
    }

    public enum RelayStatus { Closed, Opened }

    public enum WorkingMode { None, SendStatus, Scope, AutoStatus, FastStatus }

    public enum Reconnection_Options { Till_The_End_Of_Time, User_Configured_Limit, Never }

    public enum PAD_Models { Pad728, Pad837, PadRTX, PadRTX2 }

    // Animation of the status LED. On the PADRTX2 it travels as the trailing argument of the
    // firmware 'led' command ("led blue fast", "led rgb 0 0 50 slow"); on the older binary models
    // it is the blink byte of the change-LED frame, whose values these ordinals match.
    //
    // Fixed is an alias of None, not a fourth mode: the binary models call a steady LED "no
    // blinking" and the RTX2 firmware calls it "fixed", so both names resolve to the same value
    // and each reads naturally at its own call site.
    public enum Led_Blink_Modes { None = 0, Fixed = 0, Slow = 1, Fast = 2 }

    // Colours the PADRTX2 firmware accepts by name ("led blue"), as opposed to the explicit
    // "led rgb <r> <g> <b>" form. Off is the firmware's own 'led off' rather than a colour.
    public enum Led_Colors { Off, Red, Green, Blue, Yellow, Cyan, Magenta, White }

    public enum RelayAction { None, Close, Open }

    public enum Socket_Type { TCP, UDP }

    public enum Log_Level { Raw, Trace, Debug, Info, Warning, Error }
}
