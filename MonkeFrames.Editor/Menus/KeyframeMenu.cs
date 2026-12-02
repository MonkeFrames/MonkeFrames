using MonkeFrames.Editor.Attributes;
using MonkeFrames.Editor.Components;
using MonkeFrames.Editor.Interfaces;

namespace MonkeFrames.Editor.Menus;

public class KeyframeMenu : IEditorMenu
{
    public string Name => "Keyframe";
    public int Index => 6;

    [EditorMenuItem("New", Shortcut = "V")]
    public void NewKeyframe()
    {
        var studio = Replays.ReplayStudio.Instance;
        if (studio != null && studio.Active)
        {
            studio.AddKeyframeAtPlayhead();
            return;
        }
        KeyframeManager.Instance.CreateKeyframe();
    }

    [EditorMenuItem("New towards Monke", Shortcut = "T")]
    public void NewKeyframeTowardsMonke()
    {
        KeyframeManager.Instance.CreateKeyframe(lookAtPlayer: true);
    }

    [EditorMenuItem("Replace Selection", Shortcut = "X", Separator = true)]
    public void ReplaceKeyframe()
    {
        if (UIManager.Instance.Selection == -1)
        {
            UIManager.Instance.Status = "Please select a keyframe in the keyframe editor before performing this action.";
            return;
        }

        var studio = Replays.ReplayStudio.Instance;
        if (studio != null && studio.Active)
        {
            studio.UpdateSelected();
            return;
        }

        KeyframeManager.Instance.CreateKeyframe(replaceKeyframeIdx: UIManager.Instance.Selection);
    }

    [EditorMenuItem("Delete Selection", Shortcut = "Del")]
    public void DeleteKeyframe()
    {
        if (UIManager.Instance.Selection == -1)
        {
            UIManager.Instance.Status = "Please select a keyframe in the keyframe editor before performing this action.";
            return;
        }

        KeyframeManager.Instance.DeleteSelection();
    }
}