using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Media;
using Avalonia.Media.Fonts;

[assembly: UsesFeature("android.hardware.touchscreen", Required = false)]

namespace VDesk.App.Android;

public sealed class NotoCjkFontCollection : EmbeddedFontCollection
{
    public NotoCjkFontCollection() : base(
        new Uri("fonts:NotoCjk", UriKind.Absolute),
        new Uri("avares://Kekodek.Android/Assets/Fonts", UriKind.Absolute))
    {
    }
}

[Application(
    Name = "dev.kekodek.client.MainApplication",
    Label = "Kekodek",
    Icon = "@mipmap/ic_launcher",
    AllowBackup = false)]
public sealed class MainApplication : AvaloniaAndroidApplication<AndroidApp>
{
    private const string CjkFamilyUri = "fonts:NotoCjk#Noto Sans CJK KR";

    public MainApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .ConfigureFonts(fontManager =>
            {
                fontManager.AddFontCollection(new NotoCjkFontCollection());
            })
            .With(new FontManagerOptions
            {
                DefaultFamilyName = CjkFamilyUri,
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily(CjkFamilyUri)
                    }
                ]
            });
    }
}

[Activity(
    Label = "Kekodek",
    Theme = "@style/KekodekTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    Exported = true,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
    }
}
