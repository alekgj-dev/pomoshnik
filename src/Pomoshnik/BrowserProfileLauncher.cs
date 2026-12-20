namespace Pomoshnik;

/// <summary>
/// --open-browser-profile: opens Gmail, Facebook and YouTube in the agent's browser profile (Brave, or Google Chrome
/// as the fallback) so a sighted helper can log in once (Google blocks sign-in inside Playwright-launched browsers,
/// but this is a normal browser). After an upgrade from the Chrome version the profile is new (brave-profile instead
/// of chrome-profile): nothing is signed in there, so it says so (console and log); the installer's finish page and
/// the README ask the helper to sign in again once.
/// If the tray app's Chrome is running, the tabs open in it (CDP /json/new); otherwise Chrome is started the same
/// way the tray app starts it (with its DevTools port), so the tray app can use it later without a restart.
/// </summary>
static class BrowserProfileLauncher
{
    static readonly string[] Sites =
    {
        "https://mail.google.com/",
        "https://www.facebook.com/",
        "https://www.youtube.com/",
    };

    public static int Launch()
    {
        var browser = new BrowserHost();
        var oldChromeProfile = Path.Combine(AppPaths.LocalData, "chrome-profile");
        if (AppPaths.FindBrave() != null && Directory.Exists(oldChromeProfile) &&
            !string.Equals(Path.GetFullPath(AppPaths.ChromeProfileDir), Path.GetFullPath(oldChromeProfile), StringComparison.OrdinalIgnoreCase))
        {
            const string note = "Помошник сега користи Brave со нов профил: најавете се повторно еднаш на Gmail, Facebook и YouTube. " +
                                "(Pomoshnik now uses Brave with a new profile: sign in to Gmail, Facebook and YouTube again once.)";
            Console.WriteLine(note);
            Logger.Info($"open-browser-profile: the old Chrome profile {oldChromeProfile} is not used any more; sign-ins must be repeated in {AppPaths.ChromeProfileDir}");
        }
        try
        {
            // EnsureRunning returns false when the browser was already running (also when the tray app started it a
            // moment ago): then the sign-in tabs are opened in it and brought to the front.
            if (browser.EnsureRunning(Sites, foreground: true))
                Console.WriteLine($"{AppPaths.BrowserDisplayName} opened with profile {AppPaths.ChromeProfileDir}");
            else
            {
                BrowserHost.Tab? firstTab = null;
                foreach (var site in Sites)
                {
                    var tab = browser.OpenTab(site, foreground: true);
                    firstTab ??= tab;
                }
                if (firstTab != null) browser.FocusTab(firstTab);
                Console.WriteLine($"Opened the sign-in tabs in the running {AppPaths.BrowserDisplayName} (profile {AppPaths.ChromeProfileDir})");
            }
            Logger.Info($"open-browser-profile: tabs opened ({AppPaths.ChromeProfileDir})");
            return 0;
        }
        catch (BrowserHost.BrowserException ex)
        {
            Logger.Error("open-browser-profile failed", ex);
            Console.WriteLine(ex.Message);
            return 1;
        }
        catch (HttpRequestException ex)
        {
            Logger.Error("open-browser-profile: opening tabs failed", ex);
            Console.WriteLine($"Could not open tabs in the running {AppPaths.BrowserDisplayName}: " + ex.Message);
            return 1;
        }
    }
}
