using Avalonia;

namespace MessengerDesktop;

internal static class Program
{
    internal static string? ServerOverride { get; private set; }
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 1 && args[0] == "--server")
        {
            if (!Uri.TryCreate(args[1], UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                Console.Error.WriteLine("Expected an HTTP(S) backend URL without credentials, query or fragment."); return 1;
            }
            ServerOverride = uri.AbsoluteUri.TrimEnd('/');
        }
        if (args.Length > 0 && args[0] == "--check")
            return SelfCheck.Run(args.Length > 1 ? args[1] : "http://127.0.0.1:5080/messenger");
        if (args.Length > 0 && args[0] == "--check-pins")
            return PinStripCheck.Run();
        if (args.Length > 0 && args[0] == "--check-preferences")
            return PreferencesCheck.Run();
        if (args.Length > 0 && args[0] == "--check-accounts")
            return AccountsCheck.Run();
        if (args.Length > 0 && args[0] == "--check-secret-native")
        {
            if (SecretChats.SecretCrypto.Available == null)
            {
                Console.Error.WriteLine("Secret Chat native library is missing or incompatible.");
                return 1;
            }
            Console.WriteLine("PASS Secret Chat native library loaded");
            return 0;
        }
        if (args.Length > 1 && args[0] == "--check-themes")
            return ThemeExchangeCheck.Run(args[1]);
        if (args.Length > 2 && args[0] == "--preview")
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
        if (args.Length > 2 && args[0] == "--preview-manual" &&
            Uri.TryCreate(args[1], UriKind.Absolute, out var previewUri) && previewUri.IsLoopback)
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.ManualOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-antispam")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.AntispamOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-mvp")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.MvpOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-images")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.ImagesOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-states")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.StatesOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-sequences")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.SequencesOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-sharing")
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.SharingOnly = true;
        }
        if (args.Length > 2 && args[0] == "--preview-secret-chats" &&
            Uri.TryCreate(args[1], UriKind.Absolute, out var secretPreview) && secretPreview.IsLoopback)
        {
            (Preview.Server, Preview.OutDir) = (args[1], args[2]);
            Preview.SecretChatsOnly = true;
        }

        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally
        {
            Translation.MessageTranslator.Shutdown();
            Translation.TranslationLanguages.Shutdown();
        }
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Avoid separate native popup windows on macOS, where the message menu can close on opening.
            .With(new AvaloniaNativePlatformOptions { OverlayPopups = true })
            .WithInterFont()
            .LogToTrace();
}
