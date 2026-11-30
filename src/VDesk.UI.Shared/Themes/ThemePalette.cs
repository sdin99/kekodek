using Avalonia.Media;

namespace VDesk.UI.Shared.Themes;

public static class ThemePalette
{
    public static bool IsLight { get; set; }

    // Segmented Active Card & Accent Brushes
    private static readonly IBrush DarkSegActiveCard = new SolidColorBrush(Color.Parse("#1F2638"));
    private static readonly IBrush LightSegActiveCard = new SolidColorBrush(Color.Parse("#FFFFFF"));

    private static readonly IBrush DarkSegSelectedAccent = new SolidColorBrush(Color.Parse("#1C2744"));
    private static readonly IBrush LightSegSelectedAccent = new SolidColorBrush(Color.Parse("#DCE6FF"));

    private static readonly IBrush DarkSegTransparent = new SolidColorBrush(Color.Parse("#00161A26"));
    private static readonly IBrush LightSegTransparent = new SolidColorBrush(Color.Parse("#00EEF1F6"));

    // Tree & Tab Foregrounds
    private static readonly IBrush DarkFgActive = new SolidColorBrush(Color.Parse("#ECEFF5"));
    private static readonly IBrush LightFgActive = new SolidColorBrush(Color.Parse("#111827"));

    private static readonly IBrush DarkFgMuted = new SolidColorBrush(Color.Parse("#9AA4B8"));
    private static readonly IBrush LightFgMuted = new SolidColorBrush(Color.Parse("#5B6578"));

    // Active Session Tab Pill
    private static readonly IBrush DarkTabActiveBg = new SolidColorBrush(Color.Parse("#1B2642"));
    private static readonly IBrush LightTabActiveBg = new SolidColorBrush(Color.Parse("#E0EAFF"));

    private static readonly IBrush DarkTabActiveBorder = new SolidColorBrush(Color.Parse("#3D5BC9"));
    private static readonly IBrush LightTabActiveBorder = new SolidColorBrush(Color.Parse("#93B4FF"));

    // Status & Security Pills (High-contrast legible text in both Dark and Light modes!)
    private static readonly IBrush DarkPillOkBg = new SolidColorBrush(Color.Parse("#2022C55E"));
    private static readonly IBrush LightPillOkBg = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush DarkPillOkFg = new SolidColorBrush(Color.Parse("#4ADE80"));
    private static readonly IBrush LightPillOkFg = new SolidColorBrush(Color.Parse("#15803D"));

    private static readonly IBrush DarkPillWarnBg = new SolidColorBrush(Color.Parse("#24F59E0B"));
    private static readonly IBrush LightPillWarnBg = new SolidColorBrush(Color.Parse("#FEF3C7"));
    private static readonly IBrush DarkPillWarnFg = new SolidColorBrush(Color.Parse("#FBBF24"));
    private static readonly IBrush LightPillWarnFg = new SolidColorBrush(Color.Parse("#B45309"));

    private static readonly IBrush DarkPillPrimaryBg = new SolidColorBrush(Color.Parse("#244F74F3"));
    private static readonly IBrush LightPillPrimaryBg = new SolidColorBrush(Color.Parse("#DBEAFE"));
    private static readonly IBrush DarkPillPrimaryFg = new SolidColorBrush(Color.Parse("#93B4FF"));
    private static readonly IBrush LightPillPrimaryFg = new SolidColorBrush(Color.Parse("#1D4ED8"));

    private static readonly IBrush DarkPillMutedBg = new SolidColorBrush(Color.Parse("#14ECEFF5"));
    private static readonly IBrush LightPillMutedBg = new SolidColorBrush(Color.Parse("#E6EBF2"));
    private static readonly IBrush DarkPillMutedFg = new SolidColorBrush(Color.Parse("#8892A6"));
    private static readonly IBrush LightPillMutedFg = new SolidColorBrush(Color.Parse("#525E73"));

    private static readonly IBrush DarkPillDangerBg = new SolidColorBrush(Color.Parse("#24EF4444"));
    private static readonly IBrush LightPillDangerBg = new SolidColorBrush(Color.Parse("#FEE2E2"));
    private static readonly IBrush DarkPillDangerFg = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush LightPillDangerFg = new SolidColorBrush(Color.Parse("#DC2626"));

    private static readonly IBrush DarkMemTrack = new SolidColorBrush(Color.Parse("#0B0D12"));
    private static readonly IBrush LightMemTrack = new SolidColorBrush(Color.Parse("#E2E8F0"));

    // Semantic OS Emblem Accents (Legible in Dark & Light Modes)
    private static readonly IBrush DarkOsWindowsFg = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush LightOsWindowsFg = new SolidColorBrush(Color.Parse("#0284C7"));
    private static readonly IBrush DarkOsLinuxFg = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush LightOsLinuxFg = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush DarkOsContainerFg = new SolidColorBrush(Color.Parse("#22D3EE"));
    private static readonly IBrush LightOsContainerFg = new SolidColorBrush(Color.Parse("#0891B2"));

    public static IBrush SegActiveCard => IsLight ? LightSegActiveCard : DarkSegActiveCard;
    public static IBrush SegSelectedAccent => IsLight ? LightSegSelectedAccent : DarkSegSelectedAccent;
    public static IBrush SegTransparent => IsLight ? LightSegTransparent : DarkSegTransparent;

    public static IBrush FgActive => IsLight ? LightFgActive : DarkFgActive;
    public static IBrush FgMuted => IsLight ? LightFgMuted : DarkFgMuted;

    public static IBrush TabActiveBg => IsLight ? LightTabActiveBg : DarkTabActiveBg;
    public static IBrush TabActiveBorder => IsLight ? LightTabActiveBorder : DarkTabActiveBorder;

    public static IBrush PillOkBg => IsLight ? LightPillOkBg : DarkPillOkBg;
    public static IBrush PillOkFg => IsLight ? LightPillOkFg : DarkPillOkFg;
    public static IBrush PillWarnBg => IsLight ? LightPillWarnBg : DarkPillWarnBg;
    public static IBrush PillWarnFg => IsLight ? LightPillWarnFg : DarkPillWarnFg;
    public static IBrush PillPrimaryBg => IsLight ? LightPillPrimaryBg : DarkPillPrimaryBg;
    public static IBrush PillPrimaryFg => IsLight ? LightPillPrimaryFg : DarkPillPrimaryFg;
    public static IBrush PillMutedBg => IsLight ? LightPillMutedBg : DarkPillMutedBg;
    public static IBrush PillMutedFg => IsLight ? LightPillMutedFg : DarkPillMutedFg;
    public static IBrush PillDangerBg => IsLight ? LightPillDangerBg : DarkPillDangerBg;
    public static IBrush PillDangerFg => IsLight ? LightPillDangerFg : DarkPillDangerFg;

    public static IBrush MemoryBarTrack => IsLight ? LightMemTrack : DarkMemTrack;

    public static IBrush OsWindowsFg => IsLight ? LightOsWindowsFg : DarkOsWindowsFg;
    public static IBrush OsLinuxFg => IsLight ? LightOsLinuxFg : DarkOsLinuxFg;
    public static IBrush OsContainerFg => IsLight ? LightOsContainerFg : DarkOsContainerFg;
}
