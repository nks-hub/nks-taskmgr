using System.Text.Json;

namespace NksTaskMgr.WinUI;

public static partial class WinUiChecks
{
    internal static void OnlineUpdateRelease()
    {
        const string setup = "https://github.com/nks-hub/nks-taskmgr/releases/download/v0.3.0/NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe";
        string Release(string tag, string name, string url, bool prerelease = false) => $$"""
            {"tag_name":"{{tag}}","draft":false,"prerelease":{{(prerelease ? "true" : "false")}},"html_url":"https://github.com/nks-hub/nks-taskmgr/releases/tag/{{tag}}",
             "assets":[{"name":"NksTaskMgr-0.3.0-0123abc-win-x64.zip","browser_download_url":"https://github.com/nks-hub/nks-taskmgr/releases/download/{{tag}}/x.zip","size":10},
                       {"name":"{{name}}","browser_download_url":"{{url}}","size":1000}]}
            """;
        OnlineRelease? Parse(string json, string current) {
            using var document = JsonDocument.Parse(json);
            return OnlineUpdate.Parse(document.RootElement, OnlineUpdate.ParseVersion(current)!);
        }
        var found = Parse(Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", setup), "0.2.10");
        Require(found is { Size: 1000 } && found.Version == new Version(0, 3, 0) && found.SetupUrl.AbsoluteUri == setup, "A newer release did not select its x64 setup.");
        Require(Parse(Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", setup), "0.3.0") is null, "The installed version was offered as an update.");
        Require(Parse(Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", setup, true), "0.2.0") is null, "A prerelease was offered as an update.");
        Require(OnlineUpdate.ParseVersion("0.2.10") > OnlineUpdate.ParseVersion("0.2.9")!, "Versions compared as text.");
        Require(OnlineUpdate.ParseVersion("1.2") is null && OnlineUpdate.ParseVersion("1.2.3.4") is null, "A malformed version was accepted.");
        bool Rejected(string json) { try { Parse(json, "0.2.0"); return false; } catch (InvalidDataException) { return true; } }
        Require(Rejected(Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", "https://example.com/nks-hub/nks-taskmgr/releases/download/v0.3.0/a.exe")),
            "A setup hosted outside the repository was accepted.");
        Require(Rejected(Release("v0.3.0", "NksTaskMgr-0.2.9-0123abc-win-x64-setup.exe", setup)), "A setup of another version was accepted.");
        WithdrawnRelease(Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", setup), Release("v0.3.0", "NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", setup, true));
        App.Trace("Online update release parsing passed: newer x64 setup, same version, prerelease, numeric order, foreign host, version mismatch and a withdrawn release");
    }

    /// <summary>A channel that went back to 0.3.0 while setups of 0.3.1 and 0.10.0 wait in a download folder of the check's own.</summary>
    private static void WithdrawnRelease(string published, string prerelease)
    {
        Version? Offered(string json) { using var document = JsonDocument.Parse(json); return OnlineUpdate.OfferedVersion(document.RootElement); }
        Version offered = new(0, 3, 0), next = new(0, 3, 1), far = new(0, 10, 0);
        Require(Offered(published) == offered && Offered(prerelease) is null && Offered(published.Replace("\"v0.3.0\"", "\"0.3.0\"", StringComparison.Ordinal)) is null,
            "The offered version was read from a prerelease or from a tag that is not a version.");
        Require(OnlineUpdate.SetupVersion("NksTaskMgr-0.3.1-0123abc-win-x64-setup.exe") == next && OnlineUpdate.SetupVersion("NksTaskMgr-0.3.1-0123abc-win-x64.zip") is null
            && OnlineUpdate.SetupVersion("Other-0.3.1-0123abc-win-x64-setup.exe") is null && OnlineUpdate.SetupVersion("NksTaskMgr-0.3.1-0123abc-win-x64-setup.exe.part") is null,
            "The version of a downloaded setup was read from another file name.");
        string root = Path.Combine(Path.GetTempPath(), "nks-withdrawn-" + Guid.NewGuid().ToString("N")), folder = Path.Combine(root, "Downloads");
        string[] kept = ["NksTaskMgr-0.3.0-0123abc-win-x64-setup.exe", "NksTaskMgr-0.2.9-0123abc-win-x64-setup.exe", "NksTaskMgr-0.3.1-0123abc-win-x64.zip",
            "Other-0.9.0-0123abc-win-x64-setup.exe", "notes-setup.exe"];
        try {
            Directory.CreateDirectory(root);
            Require(OnlineUpdate.DiscardWithdrawn(folder, offered).Count == 0 && !Directory.Exists(folder), "A missing download folder was created or reported a deleted setup.");
            Directory.CreateDirectory(folder);
            foreach (string name in (string[])[.. kept, "NksTaskMgr-0.10.0-0123abc-win-x64-setup.exe", "NksTaskMgr-0.3.1-0123abc-win-x64-setup.exe", "NksTaskMgr-0.3.1-fedcba9-win-x64-setup.exe"])
                File.WriteAllText(Path.Combine(folder, name), "x");
            var gone = OnlineUpdate.DiscardWithdrawn(folder, offered);
            Require(gone.SequenceEqual([next, far]) && Directory.GetFiles(folder).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).SequenceEqual(kept.Order(StringComparer.Ordinal)),
                "Setups above the offered version were not exactly the files deleted.");
            Require(OnlineUpdate.DiscardWithdrawn(folder, offered).Count == 0 && Directory.GetFiles(folder).Length == kept.Length, "A second pass deleted or reported a setup again.");
            Require(OnlineUpdate.NothingNewerText(offered, offered, gone) == Loc.F("GitHub teď nabízí verzi {0}, nainstalovanou nebo starší. Stažený instalátor verze {1} je smazaný.", offered, far)
                && OnlineUpdate.NothingNewerText(new Version(0, 2, 9), offered, []) == Loc.F("GitHub teď nabízí verzi {0}, starší než nainstalovaná {1}.", new Version(0, 2, 9), offered)
                && OnlineUpdate.NothingNewerText(offered, offered, []) == Loc.F("Máte nejnovější vydanou verzi {0}.", offered)
                && OnlineUpdate.NothingNewerText(null, offered, gone) == Loc.F("Máte nejnovější vydanou verzi {0}.", offered),
                "The text for a channel without a newer release does not tell a withdrawn release, an older offer and the latest version apart.");
        } finally { Directory.Delete(root, true); }
        Require(!Directory.Exists(root), "The check left its download folder behind.");
    }
}
