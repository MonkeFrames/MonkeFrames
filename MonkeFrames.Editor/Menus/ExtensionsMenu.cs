using MonkeFrames.Editor.Attributes;
using MonkeFrames.Editor.Components;
using MonkeFrames.Editor.Interfaces;
using MonkeFrames.Editor.Utilities;
using System.Diagnostics;
using System.IO;

namespace MonkeFrames.Editor.Menus;

public class ExtensionsMenu : IEditorMenu
{
    public string Name => "Extensions";
    public int Index => 10;

    [EditorMenuItem("Extensions Gallery")]
    public void OpenExtensionsGallery()
    {
        UIManager.Instance.OpenWindow("Extension Marketplace");
    }

    [EditorMenuItem("Install", Separator = true)]
    public void InstallButton()
    {
        string filePath = Win32Utilities.OpenFile(
            "Select extension file",
            "MonkeFrames extension (*.mfextension)\0*.mfextension\0All Files\0*.*",
            SystemUtilities.GetFolder(System.Environment.SpecialFolder.UserProfile));

        if (string.IsNullOrEmpty(filePath))
            return;

        string extensionPath = Path.Combine(ExtensionsFolder, Path.GetFileName(filePath));
        try
        {
            Directory.CreateDirectory(ExtensionsFolder);
            // Picking a file that's already in the extensions folder would copy it onto itself.
            if (!SamePath(filePath, extensionPath))
                File.Copy(filePath, extensionPath, true);
        }
        catch (System.Exception ex)
        {
            UIManager.Instance.Status = "Couldn't install the extension: " + ex.Message;
            return;
        }

        UIManager.Instance.ReloadExtensions();
        UIManager.Instance.Status = "Extension installed.";
    }

    private static string ExtensionsFolder => Path.Combine(Constants.DataFolder, "extensions");

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), System.StringComparison.OrdinalIgnoreCase);

    [EditorMenuItem("Uninstall")]
    public void UninstallButton()
    {
        string filePath = Win32Utilities.OpenFile(
            "Select extension file",
            "MonkeFrames extension (*.mfextension)\0*.mfextension\0All Files\0*.*",
            ExtensionsFolder);

        if (string.IsNullOrEmpty(filePath))
            return;

        // The dialog can browse anywhere: only ever delete files that are actually installed extensions.
        if (!SamePath(Path.GetDirectoryName(filePath), ExtensionsFolder))
        {
            UIManager.Instance.Status = "Pick an extension inside the MonkeFrames extensions folder to uninstall it.";
            return;
        }

        try { File.Delete(filePath); }
        catch (System.Exception ex)
        {
            UIManager.Instance.Status = "Couldn't uninstall the extension: " + ex.Message;
            return;
        }

        UIManager.Instance.ReloadExtensions();
        UIManager.Instance.Status = "Extension uninstalled.";
    }

    [EditorMenuItem("Reload")]
    public void ReloadButton()
    {
        UIManager.Instance.ReloadExtensions();
    }

    [EditorMenuItem("Open Extensions Folder", Separator = true)]
    public void OpenExtensionsFolderButton()
    {
        Process.Start("explorer.exe", $"\"{Path.Combine(Constants.DataFolder, "extensions")}\"");
    }
}
