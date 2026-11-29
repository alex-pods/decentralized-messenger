using MessengerDesktop.Settings;

namespace MessengerDesktop;

public static class PreferencesCheck
{
    public static int Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "messenger-preferences-" + Guid.NewGuid().ToString("N"));
        var oldPath = AppPreferences.FilePath;
        Directory.CreateDirectory(directory);
        try
        {
            AppPreferences.FilePath = Path.Combine(directory, "settings.json");
            AppPreferences.Load();
            var expected = new UserPreferences { SendMode = SendMode.Enter, DoubleClick = DoubleClickAction.React, DoubleClickReaction = "🔥" };
            AppPreferences.Update(_ => expected);
            AppPreferences.Load();
            Require(AppPreferences.Current == expected && AppPreferences.SaveError == null, "Settings did not survive reload");
            File.WriteAllText(AppPreferences.FilePath, "{\"SendMode\":999,\"DoubleClick\":-1,\"DoubleClickReaction\":\"unknown\"}");
            AppPreferences.Load();
            Require(AppPreferences.Current == new UserPreferences(), "Invalid preference values were accepted");
            File.WriteAllText(AppPreferences.FilePath, "broken");
            AppPreferences.Load();
            Require(AppPreferences.Current == new UserPreferences(), "Corrupt preferences did not fall back safely");
            File.Delete(AppPreferences.FilePath);
            Directory.CreateDirectory(AppPreferences.FilePath);
            AppPreferences.Update(_ => expected);
            Require(AppPreferences.SaveError != null && AppPreferences.Current == expected, "Save failure is hidden or lost the active preferences");
            Directory.Delete(AppPreferences.FilePath);
            AppPreferences.Update(_ => expected);
            Require(AppPreferences.SaveError == null, "Save error was not cleared after recovery");
            Console.WriteLine("PASS preferences: persistence, validation, corruption, write failure/recovery");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex.Message); return 1; }
        finally
        {
            AppPreferences.FilePath = oldPath;
            Directory.Delete(directory, true);
        }
    }

    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
