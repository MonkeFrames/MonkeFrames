using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MonkeFrames.Editor.Components;
using MonkeFrames.Editor.Utilities;
using UnityEngine;

namespace MonkeFrames.Editor.Mocap;

public enum MocapRecordingState
{
    Idle,
    Recording,
    ReadyToSave,
    Saving
}

public enum MocapTargetMode
{
    LocalOnly = 0,
    Everyone = 1,
    Selected = 2
}

public class MocapPlayerInfo
{
    public string Key;
    public string Name;
    public Color Color;
    public bool IsLocal;
    public VRRig Rig;
}

public class TrackedRigSession
{
    public string Key;
    public VRRig Rig;
    public string PlayerName;
    public Color PlayerColor;
    public bool IsLocal;
    public MocapTrack Track;

    public Transform HeadTarget;
    public Transform BodyTarget;
    public Transform LeftHandTarget;
    public Transform RightHandTarget;

    public bool ResolveTargets()
    {
        if (Rig == null || !Rig.isActiveAndEnabled)
            return false;

        Transform root = Rig.transform;

        HeadTarget = root.Find("rig/head")
            ?? MocapManager.FindChildRecursive(root, "head")
            ?? (Rig.headMesh != null ? Rig.headMesh.transform : null)
            ?? (IsLocal && GorillaTagger.Instance != null && GorillaTagger.Instance.headCollider != null ? GorillaTagger.Instance.headCollider.transform : null)
            ?? (Rig.head != null ? Rig.head.rigTarget : null)
            ?? Rig.headConstraint
            ?? root;

        BodyTarget = root.Find("rig/body_pivot/body/body_new")
            ?? root.Find("rig/body_pivot/body")
            ?? root.Find("rig/body")
            ?? MocapManager.FindChildRecursive(root, "body_new")
            ?? MocapManager.FindChildRecursive(root, "body")
            ?? (Rig.mainSkin != null ? Rig.mainSkin.transform : null)
            ?? root;

        LeftHandTarget = root.Find("rig/hand.L")
            ?? MocapManager.FindChildRecursive(root, "hand.L")
            ?? (Rig.leftHandTransform != null ? Rig.leftHandTransform : null)
            ?? (Rig.leftHand != null ? Rig.leftHand.rigTarget : null)
            ?? (IsLocal && GorillaTagger.Instance != null ? GorillaTagger.Instance.leftHandTransform : null);

        RightHandTarget = root.Find("rig/hand.R")
            ?? MocapManager.FindChildRecursive(root, "hand.R")
            ?? (Rig.rightHandTransform != null ? Rig.rightHandTransform : null)
            ?? (Rig.rightHand != null ? Rig.rightHand.rigTarget : null)
            ?? (IsLocal && GorillaTagger.Instance != null ? GorillaTagger.Instance.rightHandTransform : null);

        return HeadTarget != null && LeftHandTarget != null && RightHandTarget != null;
    }

    public bool IsValid()
    {
        if (Rig == null || !Rig.isActiveAndEnabled)
            return false;
        if (!IsLocal && MocapManager.KeyOf(Rig) != Key)
            return false;
        return true;
    }

    public MocapFrame Sample(float timestamp)
    {
        if (!IsValid() && Track != null && Track.Frames != null && Track.Frames.Count > 0)
        {
            MocapFrame last = Track.Frames[Track.Frames.Count - 1];
            return new MocapFrame
            {
                Timestamp = timestamp,
                Head = last.Head,
                Body = last.Body,
                LeftHand = last.LeftHand,
                RightHand = last.RightHand,
                LeftIndex = last.LeftIndex,
                LeftMiddle = last.LeftMiddle,
                LeftThumb = last.LeftThumb,
                RightIndex = last.RightIndex,
                RightMiddle = last.RightMiddle,
                RightThumb = last.RightThumb
            };
        }

        if (HeadTarget == null || LeftHandTarget == null || RightHandTarget == null)
            ResolveTargets();

        Vector3 headPos = HeadTarget != null ? HeadTarget.position : Vector3.zero;
        Quaternion headRot = HeadTarget != null ? HeadTarget.rotation : Quaternion.identity;

        Vector3 bodyPos = BodyTarget != null ? BodyTarget.position : (Rig != null ? Rig.transform.position : Vector3.zero);
        Quaternion bodyRot = BodyTarget != null ? BodyTarget.rotation : (Rig != null ? Rig.transform.rotation : Quaternion.identity);

        Vector3 leftHandPos = LeftHandTarget != null ? LeftHandTarget.position : Vector3.zero;
        Quaternion leftHandRot = LeftHandTarget != null ? LeftHandTarget.rotation : Quaternion.identity;

        Vector3 rightHandPos = RightHandTarget != null ? RightHandTarget.position : Vector3.zero;
        Quaternion rightHandRot = RightHandTarget != null ? RightHandTarget.rotation : Quaternion.identity;

        float leftIndex = 0f;
        float leftMiddle = 0f;
        float leftThumb = 0f;
        float rightIndex = 0f;
        float rightMiddle = 0f;
        float rightThumb = 0f;

        if (IsLocal && ControllerInputPoller.instance != null)
        {
            leftIndex = Mathf.Clamp01(ControllerInputPoller.instance.leftControllerIndexFloat);
            leftMiddle = Mathf.Clamp01(ControllerInputPoller.instance.leftControllerGripFloat);
            leftThumb = (ControllerInputPoller.instance.leftControllerSecondaryButton || ControllerInputPoller.instance.leftControllerPrimaryButton) ? 1.0f : 0.0f;

            rightIndex = Mathf.Clamp01(ControllerInputPoller.instance.rightControllerIndexFloat);
            rightMiddle = Mathf.Clamp01(ControllerInputPoller.instance.rightControllerGripFloat);
            rightThumb = (ControllerInputPoller.instance.rightControllerSecondaryButton || ControllerInputPoller.instance.rightControllerPrimaryButton) ? 1.0f : 0.0f;
        }
        else if (Rig != null)
        {
            if (Rig.leftIndex != null) leftIndex = Mathf.Clamp01(Mathf.Max(Rig.leftIndex.calcT, Rig.leftIndex.triggerValue));
            if (Rig.leftMiddle != null) leftMiddle = Mathf.Clamp01(Mathf.Max(Rig.leftMiddle.calcT, Rig.leftMiddle.gripValue));
            if (Rig.leftThumb != null) leftThumb = (Rig.leftThumb.calcT > 0.1f || Rig.leftThumb.secondaryButtonPress || Rig.leftThumb.primaryButtonPress) ? Mathf.Clamp01(Rig.leftThumb.calcT > 0.1f ? Rig.leftThumb.calcT : 1.0f) : 0.0f;

            if (Rig.rightIndex != null) rightIndex = Mathf.Clamp01(Mathf.Max(Rig.rightIndex.calcT, Rig.rightIndex.triggerValue));
            if (Rig.rightMiddle != null) rightMiddle = Mathf.Clamp01(Mathf.Max(Rig.rightMiddle.calcT, Rig.rightMiddle.gripValue));
            if (Rig.rightThumb != null) rightThumb = (Rig.rightThumb.calcT > 0.1f || Rig.rightThumb.secondaryButtonPress || Rig.rightThumb.primaryButtonPress) ? Mathf.Clamp01(Rig.rightThumb.calcT > 0.1f ? Rig.rightThumb.calcT : 1.0f) : 0.0f;
        }

        return new MocapFrame
        {
            Timestamp = timestamp,
            Head = new MocapTransform(headPos, headRot),
            Body = new MocapTransform(bodyPos, bodyRot),
            LeftHand = new MocapTransform(leftHandPos, leftHandRot),
            RightHand = new MocapTransform(rightHandPos, rightHandRot),
            LeftIndex = leftIndex,
            LeftMiddle = leftMiddle,
            LeftThumb = leftThumb,
            RightIndex = rightIndex,
            RightMiddle = rightMiddle,
            RightThumb = rightThumb
        };
    }
}

[DefaultExecutionOrder(99)]
public class MocapManager : MonoBehaviour
{
    public static MocapManager Instance { get; private set; }

    public static string RecordingsFolder
    {
        get => Path.Combine(Constants.DataFolder, "mocap");
    }

    public float SampleRate = 24f;
    public MocapTargetMode TargetMode = MocapTargetMode.LocalOnly;
    public HashSet<string> SelectedPlayerKeys { get; } = new() { "local" };

    public MocapRecordingState State { get; private set; } = MocapRecordingState.Idle;
    public MocapRecording CurrentRecording { get; private set; }
    public string StatusMessage { get; private set; } = "Not Recording";
    public string LastSavedFilePath { get; private set; } = "";

    public Transform HeadTarget { get; private set; }
    public Transform BodyTarget { get; private set; }
    public Transform LeftHandTarget { get; private set; }
    public Transform RightHandTarget { get; private set; }
    public VRRig CurrentRig { get; private set; }

    public float ElapsedRecordingTime => _isRecording ? (float)(Time.realtimeSinceStartupAsDouble - _recordingStartTime) : (_recordedDuration);
    public int RecordedFrameCount => CurrentRecording?.Tracks?.Count > 0
        ? CurrentRecording.Tracks.Max(t => t.Frames?.Count ?? 0)
        : (CurrentRecording?.Frames?.Count ?? 0);
    public int ActiveTrackedCount => _isRecording ? _sessions.Count : GetTargetCount();

    private bool _isRecording = false;
    private double _recordingStartTime;
    private float _recordedDuration;
    private float _sampleAccumulator;
    private float _nextRigScanTime;

    private readonly List<TrackedRigSession> _sessions = new();

    public MocapManager()
    {
        Instance = this;
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
    }

    private void Start()
    {
        EnsureDirectories();
        ResolveTrackingTargets();
    }

    public void EnsureDirectories()
    {
        try
        {
            string folder = RecordingsFolder;
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                Console.WriteLine($"[MonkeFrames::Mocap] Created mocap directory: {folder}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Mocap] Error creating mocap directory: {ex.Message}");
        }
    }

    private void Update()
    {
        if (Time.unscaledTime >= _nextRigScanTime)
        {
            _nextRigScanTime = Time.unscaledTime + 1.0f;
            if (CurrentRig == null || !CurrentRig.isActiveAndEnabled || HeadTarget == null)
            {
                ResolveTrackingTargets();
            }
        }
    }

    private void LateUpdate()
    {
        if (!_isRecording || State != MocapRecordingState.Recording)
            return;

        SampleMotion();
    }

    public static Transform FindChildRecursive(Transform parent, string childName)
    {
        if (parent == null) return null;
        Transform direct = parent.Find(childName);
        if (direct != null) return direct;

        for (int i = 0; i < parent.childCount; i++)
        {
            Transform child = parent.GetChild(i);
            if (string.Equals(child.name, childName, StringComparison.OrdinalIgnoreCase))
                return child;

            Transform result = FindChildRecursive(child, childName);
            if (result != null) return result;
        }
        return null;
    }

    public bool ResolveTrackingTargets()
    {
        try
        {
            VRRig rig = CameraModes.LocalRig();
            if (rig == null)
            {
                CurrentRig = null;
                HeadTarget = null;
                BodyTarget = null;
                LeftHandTarget = null;
                RightHandTarget = null;
                return false;
            }

            CurrentRig = rig;
            Transform root = rig.transform;

            HeadTarget = root.Find("rig/head")
                ?? FindChildRecursive(root, "head")
                ?? (rig.headMesh != null ? rig.headMesh.transform : null)
                ?? (GorillaTagger.Instance != null && GorillaTagger.Instance.headCollider != null ? GorillaTagger.Instance.headCollider.transform : null)
                ?? (rig.head != null ? rig.head.rigTarget : null)
                ?? rig.headConstraint
                ?? root;

            BodyTarget = root.Find("rig/body_pivot/body/body_new")
                ?? root.Find("rig/body_pivot/body")
                ?? root.Find("rig/body")
                ?? FindChildRecursive(root, "body_new")
                ?? FindChildRecursive(root, "body")
                ?? (rig.mainSkin != null ? rig.mainSkin.transform : null)
                ?? root;

            LeftHandTarget = root.Find("rig/hand.L")
                ?? FindChildRecursive(root, "hand.L")
                ?? (rig.leftHandTransform != null ? rig.leftHandTransform : null)
                ?? (rig.leftHand != null ? rig.leftHand.rigTarget : null)
                ?? (GorillaTagger.Instance != null ? GorillaTagger.Instance.leftHandTransform : null);

            RightHandTarget = root.Find("rig/hand.R")
                ?? FindChildRecursive(root, "hand.R")
                ?? (rig.rightHandTransform != null ? rig.rightHandTransform : null)
                ?? (rig.rightHand != null ? rig.rightHand.rigTarget : null)
                ?? (GorillaTagger.Instance != null ? GorillaTagger.Instance.rightHandTransform : null);

            return HeadTarget != null && LeftHandTarget != null && RightHandTarget != null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Mocap] Error resolving tracking targets: {ex.Message}");
            return false;
        }
    }

    public static string KeyOf(VRRig rig)
    {
        if (rig == null) return "unknown";
        if (rig.isOfflineVRRig) return "local";
        try
        {
            NetPlayer p = rig.Creator;
            if (p != null)
            {
                if (!string.IsNullOrEmpty(p.UserId)) return p.UserId;
                return "actor" + p.ActorNumber;
            }
        }
        catch { }
        return "rig" + rig.GetInstanceID();
    }

    private List<MocapPlayerInfo> _cachedLobbyPlayers = new();
    private float _nextLobbyCacheTime = -1f;
    private List<FileInfo> _cachedSavedRecordings = new();
    private float _nextSavedCacheTime = -1f;

    public List<MocapPlayerInfo> GetLobbyPlayers(bool forceRefresh = false)
    {
        if (!forceRefresh && Time.unscaledTime < _nextLobbyCacheTime && _cachedLobbyPlayers.Count > 0)
            return _cachedLobbyPlayers;

        _nextLobbyCacheTime = Time.unscaledTime + 0.5f;
        var list = new List<MocapPlayerInfo>();
        try
        {
            VRRig local = CameraModes.LocalRig();
            if (local != null && local.isActiveAndEnabled)
            {
                list.Add(new MocapPlayerInfo
                {
                    Key = "local",
                    Name = CameraModes.PlayerName(local),
                    Color = local.playerColor,
                    IsLocal = true,
                    Rig = local
                });
            }

            foreach (VRRig rig in FindObjectsByType<VRRig>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (rig == null || !rig.isActiveAndEnabled || rig.isOfflineVRRig)
                    continue;

                NetPlayer owner = null;
                try { owner = rig.Creator; } catch { }
                if (owner == null || owner.IsLocal)
                    continue;

                list.Add(new MocapPlayerInfo
                {
                    Key = KeyOf(rig),
                    Name = CameraModes.PlayerName(rig),
                    Color = rig.playerColor,
                    IsLocal = false,
                    Rig = rig
                });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Mocap] Error scanning lobby players: {ex.Message}");
        }
        _cachedLobbyPlayers = list;
        return list;
    }

    public bool IsPlayerSelected(string key) => SelectedPlayerKeys.Contains(key);

    public void SetPlayerSelected(string key, bool selected)
    {
        if (selected) SelectedPlayerKeys.Add(key);
        else SelectedPlayerKeys.Remove(key);
    }

    public void SelectAllPlayers()
    {
        foreach (var p in GetLobbyPlayers(true))
            SelectedPlayerKeys.Add(p.Key);
    }

    public void DeselectAllPlayers()
    {
        SelectedPlayerKeys.Clear();
    }

    public int GetTargetCount()
    {
        var lobby = GetLobbyPlayers();
        switch (TargetMode)
        {
            case MocapTargetMode.LocalOnly:
                return lobby.Any(p => p.IsLocal) ? 1 : 0;
            case MocapTargetMode.Everyone:
                return lobby.Count;
            case MocapTargetMode.Selected:
                return lobby.Count(p => SelectedPlayerKeys.Contains(p.Key));
            default:
                return 1;
        }
    }

    public bool StartRecording()
    {
        if (State == MocapRecordingState.Recording || State == MocapRecordingState.Saving)
        {
            Console.WriteLine("[MonkeFrames::Mocap] Cannot start recording: already recording or saving.");
            return false;
        }

        ResolveTrackingTargets();
        EnsureDirectories();

        var lobbyPlayers = GetLobbyPlayers(true);
        var playersToRecord = new List<MocapPlayerInfo>();

        foreach (var p in lobbyPlayers)
        {
            bool shouldRecord = false;
            if (TargetMode == MocapTargetMode.LocalOnly && p.IsLocal)
                shouldRecord = true;
            else if (TargetMode == MocapTargetMode.Everyone)
                shouldRecord = true;
            else if (TargetMode == MocapTargetMode.Selected && SelectedPlayerKeys.Contains(p.Key))
                shouldRecord = true;

            if (shouldRecord)
                playersToRecord.Add(p);
        }

        if (playersToRecord.Count == 0)
        {
            StatusMessage = TargetMode switch
            {
                MocapTargetMode.LocalOnly => "Cannot record: Local Gorilla rig not found.",
                MocapTargetMode.Selected => "Cannot record: No selected players found in lobby.",
                _ => "Cannot record: No players found in lobby."
            };
            UIManager.Instance.Status = StatusMessage;
            Console.WriteLine($"[MonkeFrames::Mocap] {StatusMessage}");
            return false;
        }

        var primaryPlayer = playersToRecord.Find(p => p.IsLocal) ?? playersToRecord[0];

        CurrentRecording = new MocapRecording
        {
            Format = MocapRecording.CurrentFormat,
            FormatVersion = MocapRecording.CurrentFormatVersion,
            SampleRate = Mathf.Clamp(SampleRate, 10f, 120f),
            Metadata = new MocapMetadata
            {
                RecordedAt = DateTime.UtcNow.ToString("o"),
                PlayerName = primaryPlayer.Name,
                PlayerColorHex = $"#{ColorUtility.ToHtmlStringRGBA(primaryPlayer.Color)}",
                RecorderVersion = Constants.Version,
                CoordinateSystem = "Unity_LeftHanded_YUp"
            },
            Frames = new List<MocapFrame>(),
            Tracks = new List<MocapTrack>()
        };

        _sessions.Clear();
        foreach (var p in playersToRecord)
        {
            var track = new MocapTrack
            {
                PlayerId = p.Key,
                PlayerName = p.Name,
                PlayerColorHex = $"#{ColorUtility.ToHtmlStringRGBA(p.Color)}",
                IsLocal = p.IsLocal,
                Frames = new List<MocapFrame>()
            };

            var session = new TrackedRigSession
            {
                Key = p.Key,
                Rig = p.Rig,
                PlayerName = p.Name,
                PlayerColor = p.Color,
                IsLocal = p.IsLocal,
                Track = track
            };
            session.ResolveTargets();
            _sessions.Add(session);
            CurrentRecording.Tracks.Add(track);
        }

        _recordingStartTime = Time.realtimeSinceStartupAsDouble;
        _sampleAccumulator = 0f;
        _recordedDuration = 0f;
        _isRecording = true;
        State = MocapRecordingState.Recording;

        StatusMessage = playersToRecord.Count == 1
            ? $"Recording {primaryPlayer.Name}..."
            : $"Recording {playersToRecord.Count} players...";
        UIManager.Instance.Status = $"Mocap: {StatusMessage}";

        CaptureFrame(0f);

        return true;
    }

    public void StopRecording()
    {
        if (!_isRecording || State != MocapRecordingState.Recording)
        {
            Console.WriteLine("[MonkeFrames::Mocap] Cannot stop recording: not currently recording.");
            return;
        }

        _isRecording = false;
        _recordedDuration = (float)(Time.realtimeSinceStartupAsDouble - _recordingStartTime);

        if (CurrentRecording == null || CurrentRecording.Tracks.Count == 0 || _sessions.Count == 0)
        {
            State = MocapRecordingState.Idle;
            StatusMessage = "No frames were recorded.";
            UIManager.Instance.Status = StatusMessage;
            return;
        }

        CurrentRecording.PrepareForSave();
        CurrentRecording.Duration = _recordedDuration;

        int trackCount = CurrentRecording.Tracks.Count;
        State = MocapRecordingState.ReadyToSave;
        StatusMessage = trackCount > 1
            ? $"Recording finished: {CurrentRecording.FrameCount} frames across {trackCount} players ({_recordedDuration:0.00}s). Ready to save."
            : $"Recording finished: {CurrentRecording.FrameCount} frames ({_recordedDuration:0.00}s). Ready to save.";
        UIManager.Instance.Status = StatusMessage;
    }

    public void DiscardRecording()
    {
        if (State == MocapRecordingState.Saving)
            return;

        _isRecording = false;
        _sessions.Clear();
        CurrentRecording = null;
        _recordedDuration = 0f;
        State = MocapRecordingState.Idle;
        StatusMessage = "Not Recording";
        UIManager.Instance.Status = "Mocap recording discarded.";
    }

    private void SampleMotion()
    {
        float interval = 1f / CurrentRecording.SampleRate;
        _sampleAccumulator += Time.unscaledDeltaTime;

        if (_sampleAccumulator > 1.0f)
            _sampleAccumulator = 1.0f;

        while (_sampleAccumulator >= interval)
        {
            _sampleAccumulator -= interval;
            float timestamp = (float)(Time.realtimeSinceStartupAsDouble - _recordingStartTime);
            CaptureFrame(timestamp);
        }
    }

    private void CaptureFrame(float timestamp)
    {
        if (_sessions.Count == 0 || CurrentRecording == null)
            return;

        if (TargetMode == MocapTargetMode.Everyone)
        {
            var lobby = GetLobbyPlayers(false);
            int existingCount = _sessions[0].Track.Frames.Count;
            foreach (var p in lobby)
            {
                if (!_sessions.Any(s => s.Key == p.Key))
                {
                    var newTrack = new MocapTrack
                    {
                        PlayerId = p.Key,
                        PlayerName = p.Name,
                        PlayerColorHex = $"#{ColorUtility.ToHtmlStringRGBA(p.Color)}",
                        IsLocal = p.IsLocal,
                        Frames = new List<MocapFrame>(existingCount + 1)
                    };
                    var newSession = new TrackedRigSession
                    {
                        Key = p.Key,
                        Rig = p.Rig,
                        PlayerName = p.Name,
                        PlayerColor = p.Color,
                        IsLocal = p.IsLocal,
                        Track = newTrack
                    };
                    newSession.ResolveTargets();

                    if (existingCount > 0)
                    {
                        MocapFrame initFrame = newSession.Sample(timestamp);
                        var refFrames = _sessions[0].Track.Frames;
                        for (int i = 0; i < existingCount; i++)
                        {
                            newTrack.Frames.Add(new MocapFrame
                            {
                                Timestamp = refFrames[i].Timestamp,
                                Head = initFrame.Head,
                                Body = initFrame.Body,
                                LeftHand = initFrame.LeftHand,
                                RightHand = initFrame.RightHand,
                                LeftIndex = initFrame.LeftIndex,
                                LeftMiddle = initFrame.LeftMiddle,
                                LeftThumb = initFrame.LeftThumb,
                                RightIndex = initFrame.RightIndex,
                                RightMiddle = initFrame.RightMiddle,
                                RightThumb = initFrame.RightThumb
                            });
                        }
                    }

                    _sessions.Add(newSession);
                    CurrentRecording.Tracks.Add(newTrack);
                }
            }
        }

        foreach (var session in _sessions)
        {
            MocapFrame frame = session.Sample(timestamp);
            session.Track.Frames.Add(frame);
        }

        var primary = _sessions.Find(s => s.IsLocal) ?? _sessions[0];
        if (primary != null && primary.Track.Frames.Count > 0)
        {
            CurrentRecording.Frames.Add(primary.Track.Frames.Last());
        }
    }

    public async Task<bool> SaveRecordingAsync(string customFileName = null)
    {
        if (State != MocapRecordingState.ReadyToSave || CurrentRecording == null)
        {
            Console.WriteLine("[MonkeFrames::Mocap] Cannot save: no recording ready to save.");
            return false;
        }

        EnsureDirectories();

        string folder = RecordingsFolder;
        string timestampStr = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string baseName = string.IsNullOrWhiteSpace(customFileName) ? $"Mocap_{timestampStr}" : customFileName.Trim();
        string filename = baseName + MocapRecording.FileExtension;
        string targetPath = Path.Combine(folder, filename);

        int counter = 1;
        while (File.Exists(targetPath))
        {
            targetPath = Path.Combine(folder, $"{baseName}_{counter}{MocapRecording.FileExtension}");
            counter++;
        }

        State = MocapRecordingState.Saving;
        StatusMessage = "Saving .mfmc mocap file...";
        UIManager.Instance.Status = StatusMessage;

        MocapRecording recordingToSave = CurrentRecording;
        recordingToSave.PrepareForSave();
        recordingToSave.Duration = _recordedDuration;

        bool success = false;
        string errorMsg = null;

        await Task.Run(() =>
        {
            try
            {
                recordingToSave.SaveToFile(targetPath);
                success = true;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                success = false;
            }
        });

        if (success)
        {
            LastSavedFilePath = targetPath;
            _nextSavedCacheTime = -1f;
            State = MocapRecordingState.Idle;
            int count = recordingToSave.Tracks?.Count ?? 1;
            StatusMessage = count > 1
                ? $"Saved: {Path.GetFileName(targetPath)} ({recordingToSave.FrameCount} frames, {count} players)"
                : $"Saved: {Path.GetFileName(targetPath)} ({recordingToSave.FrameCount} frames)";
            UIManager.Instance.Status = $"Mocap: Successfully saved {Path.GetFileName(targetPath)}";
            Console.WriteLine($"[MonkeFrames::Mocap] Successfully saved recording to: {targetPath}");
            _sessions.Clear();
            CurrentRecording = null;
            return true;
        }
        else
        {
            State = MocapRecordingState.ReadyToSave;
            StatusMessage = $"Save failed: {errorMsg}";
            UIManager.Instance.Status = $"Mocap save error: {errorMsg}";
            Console.WriteLine($"[MonkeFrames::Mocap] Error saving mocap file: {errorMsg}");
            return false;
        }
    }

    public List<FileInfo> GetSavedRecordings(bool forceRefresh = false)
    {
        if (!forceRefresh && Time.unscaledTime < _nextSavedCacheTime)
            return _cachedSavedRecordings;

        _nextSavedCacheTime = Time.unscaledTime + 1.0f;
        EnsureDirectories();
        try
        {
            DirectoryInfo dir = new DirectoryInfo(RecordingsFolder);
            if (!dir.Exists)
            {
                _cachedSavedRecordings = new List<FileInfo>();
                return _cachedSavedRecordings;
            }

            _cachedSavedRecordings = dir.GetFiles("*" + MocapRecording.FileExtension, SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastWriteTime)
                .ToList();
            return _cachedSavedRecordings;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::Mocap] Error listing recordings: {ex.Message}");
            _cachedSavedRecordings = new List<FileInfo>();
            return _cachedSavedRecordings;
        }
    }
}
