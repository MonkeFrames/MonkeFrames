using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using MonkeFrames.Editor.Components;

namespace MonkeFrames.Editor.Utilities;

/// <summary>
/// Open / save pickers and "show in folder" that use the system's own: Windows' dialogs and Explorer on Windows,
/// and the desktop's native picker and file manager on Linux (Wine / Proton), falling back to Wine's dialog.
/// The picked file arrives through a callback: on Linux the game keeps running while the picker is open.
/// </summary>
public static class FileDialogs
{
    /// <summary>Filters are Win32 style: "Name\0*.a;*.b\0Name 2\0*.c\0".</summary>
    public static void OpenFile(string title, string filter, string initialFolder, Action<string> picked)
    {
        if (!LinuxDesktop.IsWine || !StartLinuxPicker("open", title, filter, initialFolder, null, picked,
                () => Win32Utilities.OpenFile(title, filter, initialFolder)))
            Deliver(picked, Win32Utilities.OpenFile(title, filter, initialFolder));
    }

    /// <summary>Asks where to save; <paramref name="picked"/> gets the chosen path (nothing is written here).</summary>
    public static void SaveFile(string title, string fileName, string extension, string filter, string initialFolder, Action<string> picked)
    {
        if (!LinuxDesktop.IsWine || !StartLinuxPicker("save", title, filter, initialFolder, fileName, path => picked(WithExtension(path, extension)),
                () => Win32Utilities.SaveFilePath(title, extension, filter, initialFolder)))
            Deliver(picked, Win32Utilities.SaveFilePath(title, extension, filter, initialFolder));
    }

    /// <summary>Opens a folder in Explorer / the Linux file manager.</summary>
    public static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            if (LinuxDesktop.IsWine && LinuxDesktop.OpenFolder(folder)) return;
            Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch (Exception ex) { Console.WriteLine($"[MonkeFrames::FileDialogs] Couldn't open '{folder}': {ex.Message}"); }
    }

    /// <summary>Opens Explorer / the Linux file manager with this file selected.</summary>
    public static void ShowFile(string file)
    {
        try
        {
            if (LinuxDesktop.IsWine && LinuxDesktop.ShowFile(file)) return;
            Process.Start("explorer.exe", $"/select,\"{file}\"");
        }
        catch (Exception ex) { Console.WriteLine($"[MonkeFrames::FileDialogs] Couldn't show '{file}': {ex.Message}"); }
    }

    // ---------------------------------------------------------------- Linux picker

    private class Pending
    {
        public string ResultFile;
        public Action<string> Picked;
        public Func<string> Fallback;
    }

    private static Pending _pending;

    /// <summary>A native picker is open (only one at a time).</summary>
    public static bool Busy => _pending != null;

    private static bool StartLinuxPicker(string kind, string title, string filter, string initialFolder, string fileName,
        Action<string> picked, Func<string> fallback)
    {
        if (_pending != null)
        {
            Status("A file picker is already open.");
            return true;   // handled: don't open a second one
        }
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "MonkeFrames");
            Directory.CreateDirectory(dir);
            string result = Path.Combine(dir, $"picker-{Guid.NewGuid():N}.txt");
            string resultUnix = LinuxDesktop.ToUnixPath(result);
            string folderUnix = LinuxDesktop.ToUnixPath(string.IsNullOrEmpty(initialFolder) ? Constants.DataFolder : initialFolder) ?? "";
            if (resultUnix == null) return false;

            var args = new List<string> { kind, resultUnix, title ?? "", folderUnix, PortalFilters(filter) };
            if (kind == "save") args.Add(fileName ?? "");
            if (!LinuxDesktop.RunHelperScript(resultUnix, args.ToArray())) return false;

            _pending = new Pending { ResultFile = result, Picked = picked, Fallback = fallback };
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::FileDialogs] Native picker didn't start: {ex.Message}");
            return false;
        }
    }

    /// <summary>Called every frame (UIManager.Update): delivers the native picker's answer once it's there.</summary>
    public static void Poll()
    {
        Pending p = _pending;
        if (p == null || !File.Exists(p.ResultFile)) return;

        string text;
        try { text = File.ReadAllText(p.ResultFile); }
        catch { return; }   // still being written
        _pending = null;
        try { File.Delete(p.ResultFile); } catch { }

        string[] lines = text.Replace("\r", "").Split(new[] { '\n' }, 2);
        switch (lines[0])
        {
            case "OK":
                string path = lines.Length > 1 ? LinuxDesktop.ToDosPath(lines[1]) : null;
                Deliver(p.Picked, path);
                break;
            case "CANCEL":
                break;
            default:
                // No portal (or no Python): Wine's own picker still works.
                Console.WriteLine($"[MonkeFrames::FileDialogs] Native picker unavailable ({(lines.Length > 1 ? lines[1] : text)}); using Wine's.");
                Deliver(p.Picked, p.Fallback());
                break;
        }
    }

    /// <summary>"Name\0*.a;*.b\0..." -> "Name|*.a;*.b\n..." for the helper script.</summary>
    private static string PortalFilters(string filter)
    {
        if (string.IsNullOrEmpty(filter)) return "";
        string[] parts = filter.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        for (int i = 0; i + 1 < parts.Length; i += 2)
            lines.Add(parts[i].Replace("|", " ").Replace("\n", " ") + "|" + parts[i + 1]);
        return string.Join("\n", lines);
    }

    private static string WithExtension(string path, string extension)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(extension) || Path.HasExtension(path)) return path;
        return path + "." + extension.TrimStart('.');
    }

    private static void Deliver(Action<string> picked, string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { picked(path); }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::FileDialogs] {ex}");
            Status("Something went wrong with that file: " + ex.Message);
        }
    }

    private static void Status(string text)
    {
        if (UIManager.Instance != null) UIManager.Instance.Status = text;
    }
}
