using MessengerDesktop.Settings;

namespace MessengerDesktop;

public static class PreferencesCheck
{
    public static int Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "messenger-preferences-" + Guid.NewGuid().ToString("N"));
        var oldPath = AppPreferences.FilePath;
        var oldPins = LocalPinStore.DirectoryPath;
        Directory.CreateDirectory(directory);
        try
        {
            AppPreferences.FilePath = Path.Combine(directory, "settings.json");
            var databasePath = AppDatabase.ForFile(AppPreferences.FilePath).DatabasePath;
            AppPreferences.Load();
            var expected = new UserPreferences
            {
                SendMode = SendMode.Enter, DoubleClick = DoubleClickAction.React, DoubleClickReaction = "🔥",
                TranslationTargetLanguage = "en"
            };
            AppPreferences.Update(_ => expected);
            AppPreferences.Load();
            Require(AppPreferences.Current == expected && AppPreferences.SaveError == null &&
                !File.Exists(AppPreferences.FilePath) && File.ReadAllBytes(databasePath).AsSpan().IndexOf("DoubleClick"u8) < 0,
                "Encrypted settings did not survive reload");
            File.Delete(databasePath);
            File.WriteAllText(AppPreferences.FilePath, "{\"SendMode\":\"Enter\"}");
            AppPreferences.Load();
            Require(AppPreferences.Current is { SendMode: SendMode.Enter, TranslationTargetLanguage: "ru" } &&
                !File.Exists(AppPreferences.FilePath),
                "Older settings did not preserve the send mode and use the default translation language");
            File.Delete(databasePath);
            File.WriteAllText(AppPreferences.FilePath,
                "{\"SendMode\":999,\"DoubleClick\":-1,\"DoubleClickReaction\":\"unknown\",\"TranslationTargetLanguage\":\"unknown\"}");
            AppPreferences.Load();
            Require(AppPreferences.Current == new UserPreferences() && !File.Exists(AppPreferences.FilePath),
                "Legacy preferences were not migrated or invalid values were accepted");
            File.Delete(databasePath);
            File.WriteAllText(AppPreferences.FilePath, "broken");
            AppPreferences.Load();
            Require(AppPreferences.Current == new UserPreferences(), "Corrupt preferences did not fall back safely");
            File.Delete(AppPreferences.FilePath);
            File.Delete(databasePath);
            Directory.CreateDirectory(databasePath);
            AppPreferences.Update(_ => expected);
            Require(AppPreferences.SaveError != null && AppPreferences.Current == expected, "Save failure is hidden or lost the active preferences");
            Directory.Delete(databasePath);
            AppPreferences.Update(_ => expected);
            Require(AppPreferences.SaveError == null, "Save error was not cleared after recovery");

            LocalPinStore.DirectoryPath = Path.Combine(directory, "pins");
            LocalPinStore.Save("https://one.example/api/dev", "u1", [new("c2", "m3", "local pin")]);
            Require(LocalPinStore.Load("https://one.example/api/dev/", "u1").Single().Text == "local pin", "Local pins did not persist");
            Require(LocalEncryptedFile.IsEncrypted(Directory.GetFiles(LocalPinStore.DirectoryPath, "*.json").Single()),
                "Local pins were written without encryption");
            Require(LocalPinStore.Load("https://one.example/api/dev", "u2").Count == 0 &&
                LocalPinStore.Load("https://two.example/api/dev", "u1").Count == 0, "Pins leaked across users or servers");
            Console.WriteLine("PASS preferences: persistence, validation, corruption, write failure/recovery; local pin account/server isolation");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex.Message); return 1; }
        finally
        {
            AppPreferences.FilePath = oldPath;
            LocalPinStore.DirectoryPath = oldPins;
            Directory.Delete(directory, true);
        }
    }

    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
