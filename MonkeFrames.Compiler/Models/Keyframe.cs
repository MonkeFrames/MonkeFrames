using Newtonsoft.Json;
using System;
using UnityEngine;

namespace MonkeFrames.Compiler.Models;

/// <summary>
/// Represents many properties of a point on the animation, such as positional, rotational, and transitional data.
/// </summary>
public struct Keyframe
{
    /// <summary>
    /// The position of the keyframe.
    /// </summary>
    public Vector3 Position = new Vector3(0, 0, 0);

    /// <summary>
    /// The rotation of the keyframe.
    /// </summary>
    public Vector3 Rotation = new Vector3(0, 0, 0);

    /// <summary>
    /// The field of view (FOV) of the keyframe.
    /// </summary>
    public float FieldOfView = 60;

    /// <summary>
    /// Transition data for the keyframe.
    /// </summary>
    public Transition Transition = Transition.Linear;

    /// <summary>
    /// Apply camera motion blur while moving from this keyframe to the next.
    /// </summary>
    public bool MotionBlur = false;

    /// <summary>
    /// Motion blur strength (0 = subtle, 1 = heavy). Only used when <see cref="MotionBlur"/> is on.
    /// </summary>
    public float MotionBlurStrength = 0.5f;

    /// <summary>
    /// Time of day (hours, 0-24) for the photoreal sky at this keyframe; blends to the next keyframe's time along
    /// the transition. -1 = not set (the Graphics window's time is used).
    /// </summary>
    public float TimeOfDay = -1f;

    /// <summary>
    /// Which properties have a keyframe here (Advanced Keyframe Editor). A property that isn't keyed glides
    /// straight through this keyframe from its previous keyframe to its next one, so each property can have
    /// keyframes at its own times. Normal keyframes key everything.
    /// </summary>
    public KeyLanes Keys = KeyLanes.All;

    /// <summary>`true` if <paramref name="lane"/> has a keyframe here.</summary>
    public readonly bool Has(KeyLanes lane) => (Keys & lane) != 0;

    /// <summary>A number that changes whenever anything that affects the compiled animation changes.</summary>
    public readonly int AnimationHash()
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + Position.GetHashCode();
            h = h * 31 + Rotation.GetHashCode();
            h = h * 31 + FieldOfView.GetHashCode();
            h = h * 31 + (MotionBlur ? 1 : 0);
            h = h * 31 + MotionBlurStrength.GetHashCode();
            h = h * 31 + TimeOfDay.GetHashCode();
            h = h * 31 + (int)Keys;
            h = h * 31 + Transition.AnimationHash();
            return h;
        }
    }

    /// <summary>
    /// The keyframe's GUID, used for equating keyframes to each other efficiently.
    /// </summary>
    [JsonIgnore]
    public string GUID = Guid.NewGuid().ToString();

    /// <summary>
    /// `true` if the project has been compiled yet; otherwise `false`.
    /// </summary>
    [JsonIgnore]
    public bool Compiled = false;

    /// <summary>
    /// The keyframe's rotation converted to a Quaternion.
    /// </summary>
    [JsonIgnore]
    public readonly Quaternion QuatRotation => Quaternion.Euler(Rotation);

    /// <summary>
    /// Determine if two keyframes are equal.
    /// </summary>
    /// <param name="left">Keyframe 1</param>
    /// <param name="right">Keyframe 2</param>
    /// <returns>`true` if keyframes are the same; otherwise `false`.</returns>
    public static bool operator ==(Keyframe? left, Keyframe? right)
    {
        if (left is null) return right is null;
        if (right is null) return left is null;
        return left.Value.GUID == right.Value.GUID;
    }

    /// <summary>
    /// Determine if two keyframes are not equal.
    /// </summary>
    /// <param name="left">Keyframe 1</param>
    /// <param name="right">Keyframe 2</param>
    /// <returns>`true` if keyframes are not the same; otherwise `false`.</returns>
    public static bool operator !=(Keyframe? left, Keyframe? right) => !(left == right);

    /// <summary>
    /// Determine if two keyframes are equal.
    /// </summary>
    /// <param name="obj">Other keyframe to compare.</param>
    /// <returns>`true` if keyframes are the same; otherwise `false`.</returns>
    public override bool Equals(object obj)
    {
        if (obj is not Keyframe other)
            return false;

        if (ReferenceEquals(this, other))
            return true;

        return this.GUID == other.GUID;
    }
    
    /// <summary>
    /// Returns the hash code for this instance.
    /// </summary>
    /// <returns>A 32-bit signed integer that is the hash code of this instance.</returns>
    public override readonly int GetHashCode()
    {
        return GUID != null ? GUID.GetHashCode() : 0;
    }

    /// <summary>
    /// Create a new Keyframe.
    /// </summary>
    [Newtonsoft.Json.JsonConstructor]
    public Keyframe() { }
}
