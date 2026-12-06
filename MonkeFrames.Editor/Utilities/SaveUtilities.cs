using MonkeFrames.Compiler;
using MonkeFrames.Compiler.Models;
using MonkeFrames.Editor.Components;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MonkeFrames.Editor.Utilities;

public static class SaveUtilities
{
    public static string ProjectDirectory => SystemUtilities.Combine(Constants.DataFolder, "projects");

    public static bool IsValidJson(string json) {
        try
        {
            JToken.Parse(json);
            return true;
        }
        catch (JsonReaderException)
        {
            return false;
        }
    }

    public static void Save()
    {
        string name = HEncodeUtilities.SafeFileName(KeyframeManager.Instance.Project.Name) + ".frames";
        FileDialogs.SaveFile("Save project", name, "frames", "MonkeFrames project\0*.frames", ProjectDirectory, path =>
        {
            File.WriteAllText(path, KeyframeManager.Instance.Project.ToJson());
            System.Console.WriteLine($"Wrote to {path}");
            UIManager.Instance.Status = "Saved " + Path.GetFileName(path);
        });
    }
}