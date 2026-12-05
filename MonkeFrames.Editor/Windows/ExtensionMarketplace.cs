using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using MonkeFrames.Editor.Classes;
using MonkeFrames.Editor.Components;
using MonkeFrames.Editor.Interfaces;
using MonkeFrames.Editor.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace MonkeFrames.Editor.Windows;

/// <summary>
/// Browse, install, update and uninstall MonkeFrames extensions published on MonkeForge
/// (GET /api/v1/mods/com.monkeframes.monkeframes/extensions).
/// </summary>
public class ExtensionMarketplace : IEditorWindow
{
    private const float RowHeight = 112f;
    private const int PageSize = 100;
    private const int MaxPages = 20;

    public string Name => "Extension Marketplace";
    public Rect Rect => new Rect(Mathf.Max(12, (Screen.width - 900) / 2), Mathf.Max(36, (Screen.height - 680) / 2),
        Mathf.Min(900, Screen.width - 24), Mathf.Min(680, Screen.height - 50));

    private readonly List<JObject> _extensions = new();
    private readonly Dictionary<string, Texture2D> _textures = new();
    private readonly HashSet<string> _textureLoads = new();
    private Vector2 _scroll;
    private Vector2 _detailScroll;
    private float _detailContentHeight = 1000f;
    private string _query = "";
    private string _error = "";
    private string _selectedGuid = "";
    private string _status = "Loading marketplace...";
    private bool _loadingGallery;
    private bool _busy;
    private int _filter;       // 0 all, 1 featured, 2 verified publishers
    private int _sort;         // 0 recently updated, 1 most downloaded, 2 name
    private int _imageIndex;
    private int _loadGeneration;

    public void OnOpen()
    {
        _selectedGuid = "";
        _error = "";
        FetchGallery();
    }

    public void OnClose() { }

    // =====================================================================
    //  MonkeForge mod objects
    // =====================================================================

    private static string Str(JToken obj, string name) =>
        obj is JObject o && o.TryGetValue(name, out JToken t) && t.Type != JTokenType.Null && t.Type != JTokenType.Object && t.Type != JTokenType.Array
            ? t.ToString() : "";

    private static bool Bool(JToken obj, string name) =>
        obj is JObject o && o.TryGetValue(name, out JToken t) && t.Type == JTokenType.Boolean && (bool)t;

    private static long Long(JToken obj, string name) =>
        obj is JObject o && o.TryGetValue(name, out JToken t) && (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) ? (long)t : 0;

    private static string Guid(JObject m) => Str(m, "guid");
    private static string Title(JObject m) => Str(m, "name") is { Length: > 0 } n ? n : Guid(m);
    private static string Publisher(JObject m) => Str(m["author"], "name");
    private static bool Verified(JObject m) => Bool(m["author"], "is_verified");
    private static bool Featured(JObject m) => Bool(m["extends"], "featured");
    private static string PageUrl(JObject m) => MonkeForge.AbsoluteUrl(Str(m, "url"));
    private static string LogoUrl(JObject m) => MonkeForge.AbsoluteUrl(Str(m, "logo"));
    private static JObject LatestRelease(JObject m) => m["latest_release"] as JObject;

    private static string Version(JObject m)
    {
        string v = Str(LatestRelease(m), "version");
        return v.Length > 0 ? v : Str(m, "current_version");
    }

    private static DateTime Updated(JObject m) =>
        DateTime.TryParse(Str(m, "updated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime d) ? d : DateTime.MinValue;

    private static string UpdatedText(JObject m)
    {
        DateTime d = Updated(m);
        return d == DateTime.MinValue ? "" : d.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>First paragraph of the (Markdown) description, for the card.</summary>
    private static string Summary(JObject m)
    {
        string d = Str(m, "description").Replace("\r", "");
        int para = d.IndexOf("\n\n", StringComparison.Ordinal);
        if (para > 0) d = d.Substring(0, para);
        d = d.Replace('\n', ' ').Trim();
        return d.Length > 220 ? d.Substring(0, 217) + "..." : d;
    }

    /// <summary>Needs buying (or a supporter tier) before it can be downloaded.</summary>
    private static bool Locked(JObject m) => (Long(m, "price_cents") > 0 || Bool(m, "gated")) && !Bool(m, "owned");

    private static string PriceText(JObject m)
    {
        long cents = Long(m, "price_cents");
        if (cents <= 0) return Bool(m, "gated") ? "Supporters" : "Free";
        string currency = Str(m, "currency").ToUpperInvariant();
        return (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture) + (currency.Length > 0 ? " " + currency : "");
    }

    /// <summary>The file to install from the latest release: a .mfextension / .dll, else a zip containing one.</summary>
    private static JObject PickDownload(JObject m)
    {
        if (LatestRelease(m)?["downloads"] is not JArray downloads) return null;
        List<JObject> files = downloads.OfType<JObject>().Where(d => Str(d, "url").Length > 0).ToList();
        return files.FirstOrDefault(d => Str(d, "filename").EndsWith(".mfextension", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(d => Str(d, "kind") == "dll")
            ?? files.FirstOrDefault(d => Str(d, "kind") == "zip");
    }

    // =====================================================================
    //  Loading
    // =====================================================================

    private void FetchGallery()
    {
        if (_loadingGallery) return;
        _loadingGallery = true;
        _error = "";
        _status = "Loading marketplace...";
        UIManager.Instance.StartCoroutine(FetchAllPages(++_loadGeneration));
    }

    /// <summary>The list is paged: fetch every page (up to a sane cap) so search and sorting cover everything.</summary>
    private IEnumerator FetchAllPages(int generation)
    {
        var items = new List<JObject>();
        long total = 0;
        MonkeForge.Failure failure = null;
        for (int page = 1; page <= MaxPages; page++)
        {
            JToken json = null;
            yield return MonkeForge.GetJson($"/mods/{MonkeForge.ModGuid}/extensions?page={page}&limit={PageSize}",
                j => json = j, f => failure = f);
            if (failure != null || json is not JObject body) break;

            List<JObject> pageItems = (body["items"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            items.AddRange(pageItems);
            total = Long(body, "total");
            if (pageItems.Count == 0 || items.Count >= total) break;
        }
        if (generation != _loadGeneration) yield break;   // a newer refresh took over

        _loadingGallery = false;
        if (failure != null)
        {
            _error = "Couldn't load extensions from MonkeForge: " + failure.Message;
            _status = "Could not load marketplace";
            yield break;
        }
        _extensions.Clear();
        _extensions.AddRange(items.Where(m => Guid(m).Length > 0));
        _status = _extensions.Count == 0
            ? "No extensions are published yet."
            : $"{_extensions.Count} extension{(_extensions.Count == 1 ? "" : "s")} on MonkeForge";
    }

    private IEnumerable<JObject> VisibleExtensions()
    {
        IEnumerable<JObject> items = _extensions;
        if (_filter == 1) items = items.Where(Featured);
        else if (_filter == 2) items = items.Where(Verified);
        if (!string.IsNullOrWhiteSpace(_query))
            items = items.Where(m => (Title(m) + " " + Publisher(m) + " " + Str(m, "description") + " " + Str(m, "category") + " " + Guid(m))
                .IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0);
        return _sort switch
        {
            1 => items.OrderByDescending(m => Long(m, "downloads")).ToList(),
            2 => items.OrderBy(Title, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => items.OrderByDescending(Featured).ThenByDescending(Updated).ToList(),
        };
    }

    // =====================================================================
    //  Drawing
    // =====================================================================

    public void OnDraw()
    {
        Rect body = new Rect(12, 34, Rect.width - 24, Rect.height - 44);
        if (!string.IsNullOrEmpty(_selectedGuid)) DrawDetails(body);
        else DrawGallery(body);
    }

    private void DrawAccount(Rect r)
    {
        if (MonkeForge.SigningIn)
        {
            GUI.Label(new Rect(r.x, r.y, r.width - 90, r.height), "Finish signing in in your browser...", Theme.MutedRight);
            if (GUI.Button(new Rect(r.xMax - 84, r.y, 84, r.height), "Cancel")) MonkeForge.CancelSignIn();
        }
        else if (MonkeForge.SignedIn)
        {
            GUI.Label(new Rect(r.x, r.y, r.width - 90, r.height), "Signed in to MonkeForge", Theme.MutedRight);
            if (GUI.Button(new Rect(r.xMax - 84, r.y, 84, r.height), "Sign out"))
            {
                MonkeForge.SignOut();
                UIManager.Instance.Status = "Signed out of MonkeForge.";
                FetchGallery();
            }
        }
        else
        {
            GUI.Label(new Rect(r.x, r.y, r.width - 130, r.height), "Sign in for extensions you've bought", Theme.MutedRight);
            if (GUI.Button(new Rect(r.xMax - 124, r.y, 124, r.height), "Sign in", Theme.AccentButton))
                MonkeForge.SignIn(error =>
                {
                    UIManager.Instance.Status = error == null ? "Signed in to MonkeForge." : "Couldn't sign in to MonkeForge: " + error;
                    if (error == null) FetchGallery();
                });
        }
    }

    private void DrawGallery(Rect body)
    {
        GUI.Label(new Rect(body.x, body.y, 220, 27), "Extension Marketplace", Theme.Title);
        DrawAccount(new Rect(body.x + 230, body.y + 1, body.width - 230 - 94, 26));
        if (GUI.Button(new Rect(body.xMax - 86, body.y + 1, 86, 26), "Refresh")) FetchGallery();

        _query = GUI.TextField(new Rect(body.x, body.y + 34, body.width * 0.36f, 30), _query);
        GUI.Label(new Rect(body.x + 8, body.y + 34, body.width * 0.36f - 16, 30),
            string.IsNullOrEmpty(_query) ? "Search extensions..." : "", Theme.Muted);

        _filter = Widgets.Segmented("market.filter", new Rect(body.x + body.width * 0.38f, body.y + 35, body.width * 0.32f, 28),
            _filter, new[] { "All", "Featured", "Verified" });
        _sort = Widgets.Segmented("market.sort", new Rect(body.xMax - body.width * 0.28f, body.y + 35, body.width * 0.28f, 28),
            _sort, new[] { "Updated", "Popular", "Name" });

        float listY = body.y + 72;
        if (!string.IsNullOrEmpty(_error))
            GUI.Label(new Rect(body.x, listY, body.width, 38), _error, Theme.MutedWrap);
        else if (_loadingGallery)
            GUI.Label(new Rect(body.x, listY, body.width, 30), "Connecting to monkeforge.org...", Theme.Muted);

        Rect view = new Rect(body.x, listY + 30, body.width, body.height - (listY - body.y) - 34);
        List<JObject> items = VisibleExtensions().ToList();
        float contentH = Math.Max(view.height, items.Count * RowHeight);
        _scroll = GUI.BeginScrollView(view, _scroll, new Rect(0, 0, view.width - 16, contentH));
        for (int i = 0; i < items.Count; i++) DrawCard(items[i], new Rect(0, i * RowHeight, view.width - 20, RowHeight - 7));
        GUI.EndScrollView();

        GUI.Label(new Rect(body.x, body.yMax - 24, body.width - 170, 20), _status, Theme.MutedSmall);
        if (GUI.Button(new Rect(body.xMax - 164, body.yMax - 25, 164, 22), "Publish on MonkeForge"))
            Application.OpenURL(MonkeForge.ModPageUrl);
    }

    private void DrawCard(JObject item, Rect r)
    {
        Theme.Fill(r, Theme.Surface, 8);
        Theme.Fill(new Rect(r.x + 1, r.y + 1, r.width - 2, r.height - 2), Theme.Field, 7);
        DrawImage(LogoUrl(item), new Rect(r.x + 10, r.y + 12, 72, 72), "MF");

        float textX = r.x + 94;
        GUI.Label(new Rect(textX, r.y + 8, r.width - 300, 23), Title(item), Theme.Title);
        string publisher = Publisher(item);
        GUI.Label(new Rect(textX, r.y + 31, r.width - 230, 20),
            string.IsNullOrEmpty(publisher) ? "Unknown publisher" : publisher, Theme.MutedSmall);

        float badgeX = textX + Mathf.Min(170, (publisher.Length * 7) + 8);
        badgeX = DrawBadge(badgeX, r.y + 32, Verified(item) ? "✓ Verified" : "Unverified", Verified(item));
        if (Featured(item)) DrawBadge(badgeX, r.y + 32, "★ Featured", true);

        string meta = $"Version {Version(item)}   ·   {PriceText(item)}";
        if (UpdatedText(item).Length > 0) meta += $"   ·   Updated {UpdatedText(item)}";
        GUI.Label(new Rect(textX, r.y + 52, r.width - 220, 19), meta, Theme.MutedSmall);
        GUI.Label(new Rect(textX, r.y + 73, r.width - 220, 30), Summary(item), Theme.MutedWrap);

        float buttonsX = r.xMax - 190;
        if (GUI.Button(new Rect(buttonsX, r.y + 19, 88, 30), "Details")) Select(item);
        DrawInstallButton(item, new Rect(buttonsX + 94, r.y + 19, 88, 30));
    }

    private static float DrawBadge(float x, float y, string text, bool accent)
    {
        Rect badge = new Rect(x, y, Mathf.Max(76, text.Length * 7 + 12), 18);
        Theme.Fill(badge, accent ? Theme.Accent.WithAlpha(0.20f) : new Color(1, 1, 1, 0.06f), 8);
        Theme.DrawText(badge, text, Theme.LabelCenterSmall, accent ? Theme.Accent : Theme.TextMuted);
        return badge.xMax + 6;
    }

    private void DrawInstallButton(JObject item, Rect rect)
    {
        if (_busy)
        {
            bool enabled = GUI.enabled;
            GUI.enabled = false;
            GUI.Button(rect, "Working...");
            GUI.enabled = enabled;
            return;
        }

        string guid = Guid(item);
        bool installed = File.Exists(InstallPath(guid));
        bool update = installed && Installed.TryGetValue(guid, out InstalledEntry entry) && entry.Version != Version(item) && PickDownload(item) != null;

        if (update)
        {
            // Update on the left half, uninstall on the right.
            Rect left = new Rect(rect.x, rect.y, rect.width * 0.62f - 2, rect.height);
            Rect right = new Rect(left.xMax + 4, rect.y, rect.xMax - left.xMax - 4, rect.height);
            if (GUI.Button(left, "Update", Theme.AccentButton)) Install(item);
            if (GUI.Button(right, "✕", Theme.DangerButton)) Uninstall(item);
            return;
        }
        if (installed)
        {
            if (GUI.Button(rect, "Uninstall", Theme.DangerButton)) Uninstall(item);
            return;
        }
        if (Locked(item))
        {
            if (GUI.Button(rect, Long(item, "price_cents") > 0 ? "Buy" : "View")) Application.OpenURL(PageUrl(item));
            return;
        }
        if (GUI.Button(rect, "Install", Theme.AccentButton)) Install(item);
    }

    private void Select(JObject item)
    {
        _selectedGuid = Guid(item);
        _imageIndex = 0;
        _detailScroll = Vector2.zero;
        _error = "";
    }

    private void DrawDetails(Rect body)
    {
        if (GUI.Button(new Rect(body.x, body.y, 86, 26), "‹ Gallery")) { _selectedGuid = ""; _error = ""; return; }
        JObject item = _extensions.FirstOrDefault(x => Guid(x) == _selectedGuid);
        if (item == null) { GUI.Label(new Rect(body.x, body.y + 38, body.width, 26), "Extension is unavailable.", Theme.Muted); return; }

        GUI.Label(new Rect(body.x + 100, body.y, body.width - 320, 26), Title(item), Theme.Title);
        if (GUI.Button(new Rect(body.xMax - 210, body.y, 104, 27), "MonkeForge ↗")) Application.OpenURL(PageUrl(item));
        DrawInstallButton(item, new Rect(body.xMax - 100, body.y, 100, 27));

        float messageHeight = string.IsNullOrEmpty(_error) ? 0 : 30;
        if (messageHeight > 0)
            GUI.Label(new Rect(body.x + 4, body.y + 30, body.width - 8, messageHeight), _error, Theme.MutedWrap);
        Rect view = new Rect(body.x, body.y + 36 + messageHeight, body.width, body.height - 38 - messageHeight);
        _detailScroll = GUI.BeginScrollView(view, _detailScroll, new Rect(0, 0, view.width - 18, _detailContentHeight));
        float y = 4;
        float width = view.width - 44;

        List<string> images = ImageUrls(item);
        if (images.Count > 0)
        {
            Rect hero = new Rect(4, y, view.width - 40, 230);
            DrawImage(images[_imageIndex % images.Count], hero, "Preview unavailable");
            if (images.Count > 1)
            {
                if (GUI.Button(new Rect(hero.x + 8, hero.center.y - 16, 35, 32), "‹")) _imageIndex = (_imageIndex - 1 + images.Count) % images.Count;
                if (GUI.Button(new Rect(hero.xMax - 43, hero.center.y - 16, 35, 32), "›")) _imageIndex = (_imageIndex + 1) % images.Count;
                GUI.Label(new Rect(hero.x, hero.yMax - 24, hero.width, 20), $"{_imageIndex + 1} / {images.Count}", Theme.MutedCenter);
            }
            y += 240;
        }

        string description = Str(item, "description");
        GUI.Label(new Rect(5, y, width, 20), "ABOUT", Theme.Header); y += 22;
        float descH = Mathf.Max(60, Theme.MutedWrap.CalcHeight(new GUIContent(description), width));
        GUI.Label(new Rect(5, y, width, descH), description, Theme.MutedWrap);
        y += descH + 10;

        JObject release = LatestRelease(item);
        string notes = Str(release, "notes");
        if (notes.Length > 0)
        {
            GUI.Label(new Rect(5, y, width, 20), $"WHAT'S NEW IN {Version(item)}", Theme.Header); y += 22;
            float notesH = Mathf.Max(20, Theme.MutedWrap.CalcHeight(new GUIContent(notes), width));
            GUI.Label(new Rect(5, y, width, notesH), notes, Theme.MutedWrap);
            y += notesH + 10;
        }

        GUI.Label(new Rect(5, y, width, 20), "DETAILS", Theme.Header); y += 23;
        DrawMetadata(ref y, width, "Publisher", Publisher(item) + (Verified(item) ? "  (verified)" : ""));
        DrawMetadata(ref y, width, "Version", Version(item));
        DrawMetadata(ref y, width, "Released", FormatDate(Str(release, "released_at")));
        DrawMetadata(ref y, width, "Updated", UpdatedText(item));
        DrawMetadata(ref y, width, "Price", PriceText(item) + (Bool(item, "owned") && Locked(item) == false && Long(item, "price_cents") > 0 ? "  (owned)" : ""));
        DrawMetadata(ref y, width, "Category", Str(item, "category"));
        DrawMetadata(ref y, width, "Downloads", Long(item, "downloads").ToString("N0", CultureInfo.InvariantCulture));
        if (Bool(item["capabilities"], "internet"))
            DrawMetadata(ref y, width, "Internet", "This extension uses the internet");
        DrawMetadata(ref y, width, "Source", Str(item, "source_url"));
        DrawMetadata(ref y, width, "Extension ID", Guid(item));

        JObject file = PickDownload(item);
        if (file != null)
            DrawMetadata(ref y, width, "File", $"{Str(file, "filename")}  ({FormatBytes(Long(file, "size"))})");
        if (Installed.TryGetValue(Guid(item), out InstalledEntry entry) && File.Exists(InstallPath(Guid(item))))
            DrawMetadata(ref y, width, "Installed", entry.Version);

        _detailContentHeight = Mathf.Max(view.height, y + 12);
        GUI.EndScrollView();
    }

    private static string FormatDate(string iso) =>
        DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime d)
            ? d.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";

    private static string FormatBytes(long bytes) =>
        bytes >= 1 << 20 ? $"{bytes / 1048576f:0.0} MB" : bytes >= 1 << 10 ? $"{bytes / 1024f:0} KB" : $"{bytes} B";

    private static void DrawMetadata(ref float y, float width, string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        GUI.Label(new Rect(6, y, 150, 20), label, Theme.MutedSmall);
        GUI.Label(new Rect(156, y, width - 158, 20), value, Theme.Muted);
        y += 22;
    }

    private static List<string> ImageUrls(JObject m)
    {
        var urls = new List<string>();
        string banner = MonkeForge.AbsoluteUrl(Str(m, "banner"));
        if (banner.Length > 0) urls.Add(banner);
        if (m["screenshots"] is JArray shots)
            foreach (JToken s in shots)
            {
                string url = MonkeForge.AbsoluteUrl(s.Type == JTokenType.Object ? Str(s, "url") : s.ToString());
                if (url.Length > 0) urls.Add(url);
            }
        if (urls.Count == 0 && LogoUrl(m).Length > 0) urls.Add(LogoUrl(m));
        return urls.Distinct().ToList();
    }

    private void DrawImage(string url, Rect rect, string placeholder)
    {
        Theme.Fill(rect, Theme.Raised, 7);
        if (string.IsNullOrEmpty(url)) { Theme.DrawText(rect, placeholder, Theme.MutedCenter, Theme.TextMuted); return; }
        if (_textures.TryGetValue(url, out Texture2D texture))
        {
            if (texture != null) GUI.DrawTexture(rect, texture, ScaleMode.ScaleToFit, true);
            else Theme.DrawText(rect, placeholder, Theme.MutedCenter, Theme.TextMuted);   // failed to load
            return;
        }
        Theme.DrawText(rect, "Loading image...", Theme.MutedCenter, Theme.TextMuted);
        if (_textureLoads.Add(url)) UIManager.Instance.StartCoroutine(LoadImage(url));
    }

    private IEnumerator LoadImage(string url)
    {
        using (UnityWebRequest request = UnityWebRequestTexture.GetTexture(url))
        {
            request.timeout = 20;
            yield return request.SendWebRequest();
            // MonkeForge serves WebP, which Unity can't decode: remember the failure instead of retrying forever.
            Texture2D tex = null;
            if (request.result == UnityWebRequest.Result.Success)
            {
                try { tex = DownloadHandlerTexture.GetContent(request); } catch { tex = null; }
            }
            _textures[url] = tex;
        }
        _textureLoads.Remove(url);
    }

    // =====================================================================
    //  Install / update / uninstall
    // =====================================================================

    private static string ExtensionsFolder => Path.Combine(Constants.DataFolder, "extensions");

    private static string InstallPath(string guid)
    {
        string safe = string.Concat((guid ?? "extension").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(ExtensionsFolder, safe + ".mfextension");
    }

    /// <summary>What was installed from MonkeForge (so updates can be offered). Lives next to the extensions.</summary>
    private class InstalledEntry
    {
        public string Version;
        public string Sha256;
        public DateTime InstalledAt;
    }

    private static string ManifestPath => Path.Combine(ExtensionsFolder, "monkeforge-installed.json");
    private static Dictionary<string, InstalledEntry> _installed;

    private static Dictionary<string, InstalledEntry> Installed
    {
        get
        {
            if (_installed != null) return _installed;
            try
            {
                _installed = File.Exists(ManifestPath)
                    ? JsonConvert.DeserializeObject<Dictionary<string, InstalledEntry>>(File.ReadAllText(ManifestPath))
                    : null;
            }
            catch (Exception ex) { Console.WriteLine($"[MonkeFrames::Marketplace] Couldn't read {ManifestPath}: {ex.Message}"); }
            return _installed ??= new Dictionary<string, InstalledEntry>();
        }
    }

    private static void SaveManifest()
    {
        try
        {
            Directory.CreateDirectory(ExtensionsFolder);
            File.WriteAllText(ManifestPath, JsonConvert.SerializeObject(Installed, Formatting.Indented));
        }
        catch (Exception ex) { Console.WriteLine($"[MonkeFrames::Marketplace] Couldn't save {ManifestPath}: {ex.Message}"); }
    }

    private void Install(JObject item)
    {
        if (_busy) return;
        JObject file = PickDownload(item);
        if (file == null)
        {
            _error = "This extension's latest release has no file MonkeFrames can install.";
            return;
        }
        _busy = true;
        _error = "";
        UIManager.Instance.StartCoroutine(DownloadExtension(item, file));
    }

    private IEnumerator DownloadExtension(JObject item, JObject file)
    {
        string guid = Guid(item);
        string name = Title(item);
        byte[] bytes = null;
        MonkeForge.Failure failure = null;
        yield return MonkeForge.Download(Str(file, "url"), b => bytes = b, f => failure = f);

        string error = null;
        if (failure != null)
        {
            error = "Download failed: " + failure.Message;
            if (failure.Status == 402) Application.OpenURL(PageUrl(item));
            else if (failure.Status == 401 && !MonkeForge.SignedIn) error += " Sign in (top right) and try again.";
        }
        else
            error = InstallBytes(guid, Version(item), file, bytes);

        _busy = false;
        if (error != null)
        {
            _error = error;
            yield break;
        }

        _error = "";
        UIManager.Instance.ReloadExtensions();
        UIManager.Instance.Status = $"Installed {name} {Version(item)}";
    }

    /// <summary>Checks and installs a downloaded release file. Returns null, or why it couldn't be installed.</summary>
    private static string InstallBytes(string guid, string version, JObject file, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return "MonkeForge returned an empty file.";

        // The download must be exactly the file the listing describes.
        string expected = Str(file, "sha256");
        string actual = MonkeForge.Hex(MonkeForge.Sha256(bytes));
        if (expected.Length > 0 && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            return "The downloaded file doesn't match MonkeForge's checksum, so it wasn't installed. Try again.";

        if (Str(file, "kind") == "zip" && !Str(file, "filename").EndsWith(".mfextension", StringComparison.OrdinalIgnoreCase))
        {
            bytes = ExtractFromZip(bytes, out string zipError);
            if (bytes == null) return zipError;
        }

        string path = InstallPath(guid);
        string staged = path + ".download";
        try
        {
            Directory.CreateDirectory(ExtensionsFolder);
            File.WriteAllBytes(staged, bytes);
            AssemblyName.GetAssemblyName(staged);   // must be a .NET assembly
            File.Copy(staged, path, true);
            File.Delete(staged);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(staged)) File.Delete(staged); } catch { }
            return "The downloaded file is not a valid MonkeFrames extension: " + ex.Message;
        }

        Installed[guid] = new InstalledEntry { Version = version, Sha256 = actual, InstalledAt = DateTime.UtcNow };
        SaveManifest();
        return null;
    }

    /// <summary>The extension inside a zip release: its .mfextension, or its only .dll.</summary>
    private static byte[] ExtractFromZip(byte[] zip, out string error)
    {
        error = null;
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            List<ZipArchiveEntry> candidates = archive.Entries.Where(e => e.Name.EndsWith(".mfextension", StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0)
                candidates = archive.Entries.Where(e => e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count != 1)
            {
                error = candidates.Count == 0
                    ? "The release zip has no .mfextension file in it."
                    : "The release zip has more than one possible extension file in it.";
                return null;
            }
            // Only the entry's bytes are used (never its path), so a crafted zip can't write outside the folder.
            using Stream s = candidates[0].Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            error = "The release zip couldn't be read: " + ex.Message;
            return null;
        }
    }

    private void Uninstall(JObject item)
    {
        if (_busy) return;
        string guid = Guid(item);
        string path = InstallPath(guid);
        if (!File.Exists(path)) { _error = "This extension was not installed through the marketplace."; return; }
        try { File.Delete(path); }
        catch (Exception ex) { _error = "Could not uninstall extension: " + ex.Message; return; }

        if (Installed.Remove(guid)) SaveManifest();
        UIManager.Instance.ReloadExtensions();
        _error = "";
        UIManager.Instance.Status = $"Uninstalled {Title(item)}";
    }
}
