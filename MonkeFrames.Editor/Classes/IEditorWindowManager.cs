using MonkeFrames.Editor.Components;
using MonkeFrames.Editor.Interfaces;
using MonkeFrames.Editor.UI;
using System;
using UnityEngine;

namespace MonkeFrames.Editor.Classes;

public class IEditorWindowManager
{
    public static int WindowIDs = 0;
    public static GUIStyle WindowStyle => Theme.WindowStyle;

    /// <summary>Seconds a window takes to open/close at 1x animation speed.</summary>
    public const float TransitionTime = 0.24f;

    public IEditorWindow Window;

    /// <summary>The extension window this manages (null for MonkeFrames' own windows, which have <see cref="Window"/>).</summary>
    public MonkeFrames.Extensions.FramesWindow Source;
    private bool _sourceShowing;
    public Rect WindowPosition;
    public int WindowID;

    public string Name;
    public Action OnOpen;
    public Action OnClose;
    public Action OnDraw;

    public bool Visible = false;
    public bool LastVisible = false;

    /// <summary>A window can ask to be resized from inside its OnDraw (applied after the window is drawn).</summary>
    public Vector2? RequestedSize;

    /// <summary>Linear 0..1 open progress. Eased when drawn.</summary>
    public float Progress;

    public IEditorWindowManager(IEditorWindow window)
    {
        Window = window;
        WindowPosition = window.Rect;

        WindowIDs++;
        WindowID = WindowIDs;

        Name = window.Name;

        OnOpen = window.OnOpen;
        OnClose = window.OnClose;
        OnDraw = window.OnDraw;
    }

    public IEditorWindowManager(MonkeFrames.Extensions.FramesWindow source)
        : this(source.Name, source.Size, () => source.OnOpen?.Invoke(), () => source.OnClose?.Invoke(), () => source.OnDraw?.Invoke())
    {
        // Call through the window so an extension can swap OnDraw/OnOpen/OnClose after creating it.
        Source = source;
        _sourceShowing = source.Showing;
        Visible = source.Showing;
    }

    public IEditorWindowManager(string name, System.Numerics.Vector2 size, Action onOpen, Action onClose, Action onDraw)
    {
        WindowPosition = new Rect(10, 10, size.X, size.Y);

        WindowIDs++;
        WindowID = WindowIDs;

        Name = name;

        OnOpen = onOpen;
        OnClose = onClose;
        OnDraw = onDraw;
    }

    /// <summary>Advance the open/close transition. Called once per frame from UIManager.Update.</summary>
    public void Tick(float dt)
    {
        // An extension called Show() / Hide() on its window.
        if (Source != null && Source.Showing != _sourceShowing)
        {
            _sourceShowing = Source.Showing;
            Visible = _sourceShowing;
        }

        float target = Visible ? 1f : 0f;
        Progress = Mathf.MoveTowards(Progress, target, dt * Anim.Speed / TransitionTime);
    }

    /// <summary>Eased visibility used for alpha.</summary>
    private float Alpha => (Visible ? Anim.OutCubic(Progress) : Anim.InCubic(Progress) * 0.85f + Progress * 0.15f)
        * (UIManager.Instance != null ? UIManager.Instance.UIAlpha : 1f);

    /// <summary>Eased scale: pops in with a little overshoot, shrinks slightly when closing.</summary>
    private float Scale => Visible
        ? Mathf.LerpUnclamped(0.9f, 1f, Anim.OutBack(Progress))
        : Mathf.Lerp(0.95f, 1f, Anim.OutCubic(Progress));

    private void CreateWindow(int windowId)
    {
        // Window layout
        //  _________________________________
        // | [icon] Window Name          [×] | <-- title bar (drawn here)
        // |=====accent line (animates)======|
        // |                                 |
        // |     content (Window.OnDraw)     |
        // |_________________________________|

        GUI.color = new Color(1, 1, 1, Alpha);

        // Swallow input while the window is fading out so nothing is clicked by accident.
        if (!Visible && (Event.current.isMouse || Event.current.isKey))
            Event.current.Use();

        float w = WindowPosition.width;
        bool focused = UIManager.Instance.FocusedWindow == WindowID;

        // Title bar
        GUI.DrawTexture(new Rect(10, 7, 16, 16), UIManager.Instance.Icon);
        Theme.DrawText(new Rect(32, 5, w - 70, 20), Name, Theme.Title, focused ? Theme.Text : Theme.TextMuted);

        // Accent line grows out from the centre as the window opens
        float line = Anim.OutCubic(Progress);
        Theme.Fill(new Rect(0, Theme.TitleHeight - 2, w, 1), Theme.Border, 0);
        float lw = (w - 24) * line * (focused ? 1f : 0.35f);
        Theme.Fill(new Rect(w / 2f - lw / 2f, Theme.TitleHeight - 2.5f, lw, 2), Theme.Accent.WithAlpha(focused ? 0.9f : 0.5f), 1);

        // Close button (red hover fade)
        Rect close = new Rect(w - 28, 5, 20, 20);
        float ch = Anim.To("win.close." + WindowID, close.Contains(Event.current.mousePosition) ? 1f : 0f, 20f);
        if (ch > 0.01f)
            Theme.Fill(close, Theme.Danger.WithAlpha(0.85f * ch), 10);
        Theme.DrawText(new Rect(close.x, close.y - 1, close.width, close.height), "×", Theme.LabelCenter,
            Color.Lerp(Theme.TextMuted, Color.white, ch));

        if (GUI.Button(close, GUIContent.none, GUIStyle.none))
            Visible = false;

        if (Event.current.type == EventType.MouseDown)
            UIManager.Instance.FocusedWindow = WindowID;

        try
        {
            OnDraw();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error drawing window \"{Name}\" ({WindowID}): {ex.Message}");
        }

        GUI.DragWindow(new Rect(0, 0, w - 32, Theme.TitleHeight));
    }

    public void Draw()
    {
        // Fire open/close callbacks *before* drawing so OnDraw never runs un-initialised.
        if (Visible != LastVisible)
        {
            // Keep the extension's FramesWindow.Showing in step (e.g. the user closed it with ×).
            if (Source != null && Source.Showing != Visible)
            {
                if (Visible) Source.Show(); else Source.Hide();
                _sourceShowing = Visible;
            }

            LastVisible = Visible;

            // A throwing callback must not break drawing of every other window (or retry every frame).
            try
            {
                if (Visible) OnOpen?.Invoke();
                else OnClose?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error {(Visible ? "opening" : "closing")} window \"{Name}\": {ex}");
            }

            if (Visible)
            {
                UIManager.Instance.FocusedWindow = WindowID;
                GUI.BringWindowToFront(WindowID);
            }
        }

        if (!Visible && Progress <= 0f)
            return;

        Color prevColor = GUI.color;
        Color prevBg = GUI.backgroundColor;
        Matrix4x4 prevMatrix = GUI.matrix;

        float alpha = Alpha;
        GUI.color = new Color(1, 1, 1, alpha);
        GUI.backgroundColor = Color.white;

        // Slide up + scale around the window centre while animating.
        Rect drawRect = WindowPosition;
        drawRect.y += (1f - Anim.OutCubic(Progress)) * (Visible ? 14f : 6f);

        bool animating = Progress < 1f;
        if (animating)
        {
            float s = Scale;
            GUIUtility.ScaleAroundPivot(new Vector2(s, s), drawRect.center);
        }

        Rect result = GUI.Window(WindowID, drawRect, CreateWindow, GUIContent.none, WindowStyle);

        // Only accept drag results once the window is settled (the draw rect is offset while animating).
        if (!animating && Visible)
            WindowPosition = result;
        if (RequestedSize.HasValue)
        {
            WindowPosition.size = RequestedSize.Value;
            RequestedSize = null;
        }

        GUI.matrix = prevMatrix;
        GUI.color = prevColor;
        GUI.backgroundColor = prevBg;

        // Keep windows reachable on screen.
        WindowPosition.x = Mathf.Clamp(WindowPosition.x, -WindowPosition.width + 80, Screen.width - 80);
        WindowPosition.y = Mathf.Clamp(WindowPosition.y, UIManager.MenuBarHeight, Screen.height - 40);
    }
}
