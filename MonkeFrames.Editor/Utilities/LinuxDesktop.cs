using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace MonkeFrames.Editor.Utilities;

/// <summary>
/// Running on Linux under Wine / Proton: the real home and Documents folders, path conversion, and launching the
/// native file picker / file manager through Resources/linux-desktop.py.
/// </summary>
public static class LinuxDesktop
{
    private static bool? _isWine;

    /// <summary>The game is running under Wine / Proton (on Linux).</summary>
    public static bool IsWine => _isWine ??= SystemUtilities.IsLinux();

    // ---------------------------------------------------------------- paths

    [DllImport("kernel32.dll", EntryPoint = "wine_get_unix_file_name", CharSet = CharSet.Unicode)]
    private static extern IntPtr WineGetUnixFileName(string dosPath);

    [DllImport("kernel32.dll", EntryPoint = "wine_get_dos_file_name")]
    private static extern IntPtr WineGetDosFileName(byte[] unixPath);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcessHeap();

    [DllImport("kernel32.dll")]
    private static extern bool HeapFree(IntPtr heap, uint flags, IntPtr mem);

    /// <summary>"Z:\home\me\x" -> "/home/me/x" (works for C:\ inside the prefix too). null if Wine can't map it.</summary>
    public static string ToUnixPath(string dosPath)
    {
        if (string.IsNullOrEmpty(dosPath)) return null;
        try
        {
            IntPtr p = WineGetUnixFileName(Path.GetFullPath(dosPath));
            if (p == IntPtr.Zero) return null;
            try { return ReadUtf8(p); }
            finally { HeapFree(GetProcessHeap(), 0, p); }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Linux] Couldn't convert '{dosPath}' to a Linux path: {ex.Message}");
            return null;
        }
    }

    /// <summary>"/home/me/x" -> "Z:\home\me\x". null if Wine can't map it.</summary>
    public static string ToDosPath(string unixPath)
    {
        if (string.IsNullOrEmpty(unixPath)) return null;
        try
        {
            IntPtr p = WineGetDosFileName(Utf8Z(unixPath));
            if (p == IntPtr.Zero) return null;
            try
            {
                string path = Marshal.PtrToStringUni(p);
                // Wine answers with an NT path ("\\?\Z:\...") when there's no drive letter for it.
                return path != null && path.StartsWith(@"\\?\") ? path.Substring(4) : path;
            }
            finally { HeapFree(GetProcessHeap(), 0, p); }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Linux] Couldn't convert '{unixPath}' to a Wine path: {ex.Message}");
            return null;
        }
    }

    private static string _homeUnix;

    /// <summary>The user's real Linux home folder ("/home/me"), not Wine's C:\users\steamuser.</summary>
    public static string HomeUnix
    {
        get
        {
            if (_homeUnix != null) return _homeUnix;
            // Wine sets WINEHOMEDIR to "\??\Z:\home\me"; HOME is usually passed through too.
            string wineHome = Environment.GetEnvironmentVariable("WINEHOMEDIR");
            if (!string.IsNullOrEmpty(wineHome))
                _homeUnix = ToUnixPath(wineHome.StartsWith(@"\??\") ? wineHome.Substring(4) : wineHome);
            if (string.IsNullOrEmpty(_homeUnix))
            {
                string home = Environment.GetEnvironmentVariable("HOME");
                if (!string.IsNullOrEmpty(home) && home.StartsWith("/")) _homeUnix = home;
            }
            return _homeUnix = (_homeUnix ?? "").TrimEnd('/');
        }
    }

    /// <summary>The real home folder as a path the game can use ("Z:\home\me"), or null.</summary>
    public static string HomeFolder => string.IsNullOrEmpty(HomeUnix) ? null : ToDosPath(HomeUnix);

    /// <summary>
    /// The real Documents folder (XDG_DOCUMENTS_DIR from ~/.config/user-dirs.dirs, so it follows a renamed or
    /// translated folder), as a path the game can use. ~/Documents if that isn't set. null if there's no home.
    /// </summary>
    public static string DocumentsFolder
    {
        get
        {
            string home = HomeUnix;
            if (string.IsNullOrEmpty(home)) return null;
            string docs = ReadXdgUserDir("XDG_DOCUMENTS_DIR", home);
            if (string.IsNullOrEmpty(docs) || docs == home) docs = home + "/Documents";
            return ToDosPath(docs);
        }
    }

    private static string ReadXdgUserDir(string key, string home)
    {
        try
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config) || !config.StartsWith("/")) config = home + "/.config";
            string file = ToDosPath(config + "/user-dirs.dirs");
            if (file == null || !File.Exists(file)) return null;

            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (!line.StartsWith(key + "=")) continue;
                string value = line.Substring(key.Length + 1).Trim().Trim('"');
                if (value.StartsWith("$HOME")) value = home + value.Substring(5);
                return value.StartsWith("/") ? value.TrimEnd('/') : null;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Linux] Couldn't read user-dirs.dirs: {ex.Message}");
        }
        return null;
    }

    // ---------------------------------------------------------------- running native programs

    // Wine's own way to start a native Linux program (winebrowser uses it to open links).
    [DllImport("ntdll.dll", EntryPoint = "__wine_unix_spawnvp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WineUnixSpawnvp(IntPtr argv, int wait);

    /// <summary>Starts a native Linux program (argv[0] is looked up on the PATH) without waiting for it.</summary>
    public static bool Spawn(params string[] argv)
    {
        var allocated = new List<IntPtr>();
        IntPtr array = IntPtr.Zero;
        try
        {
            array = Marshal.AllocHGlobal(IntPtr.Size * (argv.Length + 1));
            for (int i = 0; i < argv.Length; i++)
            {
                byte[] bytes = Utf8Z(argv[i]);
                IntPtr s = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, s, bytes.Length);
                allocated.Add(s);
                Marshal.WriteIntPtr(array, i * IntPtr.Size, s);
            }
            Marshal.WriteIntPtr(array, argv.Length * IntPtr.Size, IntPtr.Zero);
            return WineUnixSpawnvp(array, 0) == 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Linux] Couldn't start {argv[0]}: {ex.Message}");
            return false;
        }
        finally
        {
            foreach (IntPtr s in allocated) Marshal.FreeHGlobal(s);
            if (array != IntPtr.Zero) Marshal.FreeHGlobal(array);
        }
    }

    // Steam's runtime container has python3.13 but no "python3" name, so take whichever python 3 there is.
    // LD_PRELOAD (the Steam overlay) and Proton's library paths are meant for the game, not for Python.
    private const string RunHelper =
        "unset LD_PRELOAD LD_LIBRARY_PATH; " +
        "py=$(command -v python3 || ls /usr/bin/python3.* 2>/dev/null | grep -E '/python3\\.[0-9]+$' | sort -V | tail -n 1); " +
        "out=\"$1\"; shift; " +
        "if [ -n \"$py\" ]; then \"$py\" -I \"$@\"; fi; " +
        "if [ -n \"$out\" ] && [ ! -s \"$out\" ]; then printf 'FAIL\\nthe desktop helper did not run (is Python 3 installed?)' > \"$out\"; fi";

    /// <summary>
    /// Runs linux-desktop.py with these arguments. <paramref name="resultFile"/> (a Linux path, or null) gets
    /// "FAIL" written to it when the script couldn't run at all.
    /// </summary>
    public static bool RunHelperScript(string resultFile, params string[] args)
    {
        string script = HelperScriptUnixPath();
        if (script == null) return false;
        var argv = new List<string> { "/bin/sh", "-c", RunHelper, "monkeframes-helper", resultFile ?? "", script };
        argv.AddRange(args);
        return Spawn(argv.ToArray());
    }

    private static string _helperScript;

    /// <summary>Writes the helper script into the temp folder (once per session) and returns its Linux path.</summary>
    private static string HelperScriptUnixPath()
    {
        if (_helperScript != null) return _helperScript;
        try
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("linuxDesktopHelper");
            if (stream == null) return null;
            string dir = Path.Combine(Path.GetTempPath(), "MonkeFrames");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "linux-desktop.py");
            using (FileStream file = File.Create(path))
                stream.CopyTo(file);
            return _helperScript = ToUnixPath(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Linux] Couldn't write the desktop helper: {ex.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- file manager

    /// <summary>Opens a folder in the Linux file manager.</summary>
    public static bool OpenFolder(string folder)
    {
        string unix = ToUnixPath(folder);
        return unix != null && RunHelperScript(null, "folder", unix);
    }

    /// <summary>Opens the Linux file manager with this file selected.</summary>
    public static bool ShowFile(string file)
    {
        string unix = ToUnixPath(file);
        return unix != null && RunHelperScript(null, "show", unix);
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] Utf8Z(string s)
    {
        byte[] text = Encoding.UTF8.GetBytes(s);
        byte[] z = new byte[text.Length + 1];
        Buffer.BlockCopy(text, 0, z, 0, text.Length);
        return z;
    }

    private static string ReadUtf8(IntPtr p)
    {
        int len = 0;
        while (Marshal.ReadByte(p, len) != 0) len++;
        byte[] bytes = new byte[len];
        Marshal.Copy(p, bytes, 0, len);
        return Encoding.UTF8.GetString(bytes);
    }
}
