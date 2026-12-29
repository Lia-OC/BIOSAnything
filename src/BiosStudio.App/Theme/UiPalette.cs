namespace BiosStudio.App.Theme;

/// <summary>
/// Complete colour palette for one theme mode. Built once per mode (Light = default, Dark = optional);
/// all UI code reads colours through <see cref="Ui"/> properties so a theme switch only needs a re-read.
/// </summary>
public sealed class UiPalette
{
    public bool IsDark { get; init; }

    // ---- Surfaces ----
    public Color Bg { get; init; }
    public Color Bar { get; init; }
    public Color Panel { get; init; }
    public Color PanelAlt { get; init; }
    public Color Card { get; init; }
    public Color CardHover { get; init; }
    public Color Input { get; init; }
    public Color Border { get; init; }
    public Color Hair { get; init; }
    public Color Divider { get; init; }
    public Color BtnFace { get; init; }
    public Color BtnHot { get; init; }
    public Color MenuBg { get; init; }
    public Color HoverBg { get; init; }
    public Color Sel { get; init; }
    public Color SelHot { get; init; }
    public Color Shadow { get; init; }

    // ---- Text ----
    public Color Text { get; init; }
    public Color TextHi { get; init; }
    public Color Muted { get; init; }
    public Color Dim { get; init; }

    // ---- Accent (single primary accent) ----
    public Color Accent { get; init; }
    public Color AccentHot { get; init; }
    public Color AccentDown { get; init; }
    public Color OnAccent { get; init; }
    public Color AccentSoft { get; init; }
    public Color FocusRing { get; init; }

    // ---- Secondary accent (pending edits / write warnings) ----
    public Color Accent2 { get; init; }
    public Color Accent2Hot { get; init; }

    // ---- Semantic status ----
    public Color Safe { get; init; }
    public Color SafeBg { get; init; }
    public Color Warning { get; init; }
    public Color WarningBg { get; init; }
    public Color Danger { get; init; }
    public Color DangerBg { get; init; }
    public Color Critical { get; init; }
    public Color CriticalBg { get; init; }
    public Color InfoBg { get; init; }

    // ---- Tree / node semantics ----
    public Color NodeGreen { get; init; }
    public Color NodeBlue { get; init; }
    public Color NodeCyan { get; init; }
    public Color NodeGray { get; init; }
    public Color NodeBrown { get; init; }
    public Color NodeRed { get; init; }
    public Color NodeText { get; init; }
    public Color NodeWarn { get; init; }
    public Color NodePurple { get; init; }

    private static Color Hex(int rgb) => Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);

    /// <summary>Light theme (default): white cards on a soft grey canvas, single blue accent.</summary>
    public static UiPalette Light { get; } = new()
    {
        IsDark = false,
        Bg = Hex(0xF3F4F6),
        Bar = Hex(0xFFFFFF),
        Panel = Hex(0xFFFFFF),
        PanelAlt = Hex(0xF8F9FB),
        Card = Hex(0xFFFFFF),
        CardHover = Hex(0xF7F9FC),
        Input = Hex(0xFFFFFF),
        Border = Hex(0xE1E4E8),
        Hair = Hex(0xEDEFF2),
        Divider = Hex(0xE1E4E8),
        BtnFace = Hex(0xFFFFFF),
        BtnHot = Hex(0xF0F2F5),
        MenuBg = Hex(0xFFFFFF),
        HoverBg = Hex(0xEEF1F5),
        Sel = Hex(0xE3ECFD),
        SelHot = Hex(0xD6E4FC),
        Shadow = Color.FromArgb(18, 0, 0, 0),

        Text = Hex(0x1B1F24),
        TextHi = Hex(0x0D1117),
        Muted = Hex(0x57606A),
        Dim = Hex(0x6E7781),

        Accent = Hex(0x2563EB),
        AccentHot = Hex(0x1D4ED8),
        AccentDown = Hex(0x1E40AF),
        OnAccent = Hex(0xFFFFFF),
        AccentSoft = Hex(0xE8EFFD),
        FocusRing = Hex(0x2563EB),

        Accent2 = Hex(0xB45309),
        Accent2Hot = Hex(0x92400E),

        Safe = Hex(0x1A7F37),
        SafeBg = Hex(0xDDF4E4),
        Warning = Hex(0x8A5300),
        WarningBg = Hex(0xFFF1CC),
        Danger = Hex(0xB42318),
        DangerBg = Hex(0xFDE8E8),
        Critical = Hex(0xB42318),
        CriticalBg = Hex(0xFDE8E8),
        InfoBg = Hex(0xE3F0FF),

        NodeGreen = Hex(0x1A7F37),
        NodeBlue = Hex(0x1F5FBF),
        NodeCyan = Hex(0x0E7490),
        NodeGray = Hex(0x57606A),
        NodeBrown = Hex(0x92400E),
        NodeRed = Hex(0xB42318),
        NodeText = Hex(0x1B1F24),
        NodeWarn = Hex(0x8A5300),
        NodePurple = Hex(0x6D28D9),
    };

    /// <summary>Dark theme: graphite surfaces with a light-blue accent, same hierarchy as light.</summary>
    public static UiPalette Dark { get; } = new()
    {
        IsDark = true,
        Bg = Hex(0x0F1216),
        Bar = Hex(0x151A1F),
        Panel = Hex(0x171C21),
        PanelAlt = Hex(0x1B2127),
        Card = Hex(0x1B2127),
        CardHover = Hex(0x20272E),
        Input = Hex(0x12171C),
        Border = Hex(0x2A323B),
        Hair = Hex(0x222A32),
        Divider = Hex(0x2A323B),
        BtnFace = Hex(0x232B33),
        BtnHot = Hex(0x2B3540),
        MenuBg = Hex(0x1D242B),
        HoverBg = Hex(0x1E252D),
        Sel = Hex(0x22303F),
        SelHot = Hex(0x2A3A4C),
        Shadow = Color.FromArgb(70, 0, 0, 0),

        Text = Hex(0xE6E9ED),
        TextHi = Hex(0xFFFFFF),
        Muted = Hex(0x9AA5B1),
        Dim = Hex(0x7A8694),

        Accent = Hex(0x5B9CF5),
        AccentHot = Hex(0x7FB2F8),
        AccentDown = Hex(0x3F82E0),
        OnAccent = Hex(0x0A1220),
        AccentSoft = Hex(0x1B2C45),
        FocusRing = Hex(0x7FB2F8),

        Accent2 = Hex(0xE3B341),
        Accent2Hot = Hex(0xF0C869),

        Safe = Hex(0x56D364),
        SafeBg = Hex(0x17301F),
        Warning = Hex(0xE3B341),
        WarningBg = Hex(0x3A2E12),
        Danger = Hex(0xFF7B72),
        DangerBg = Hex(0x3D1D1D),
        Critical = Hex(0xFF6B6B),
        CriticalBg = Hex(0x3B1517),
        InfoBg = Hex(0x152A3D),

        NodeGreen = Hex(0x7ED391),
        NodeBlue = Hex(0x7FB2FF),
        NodeCyan = Hex(0x56C8E0),
        NodeGray = Hex(0x9AA3B8),
        NodeBrown = Hex(0xE0A870),
        NodeRed = Hex(0xFF8A80),
        NodeText = Hex(0xD6DAE4),
        NodeWarn = Hex(0xE6BE6E),
        NodePurple = Hex(0xBD93F9),
    };
}
