using System;
using UnityEngine;
using UnityEngine.EventSystems;

// The scroll wheel as the pianola's tempo lever: scroll down to slow the roll (and so the music and
// the whole mechanism) down, scroll up to speed it back up. It only works at the pianola, i.e. at one
// of ActivePoints (the pianola view and its stations); elsewhere the wheel is free for other things.
// Every new roll starts at its own tempo again ("Normal", speed 1).
// Steps are in octaves of speed, so each notch feels the same at any tempo. The optional Lever
// transform swings with the tempo, around its local z axis.
public class TempoLever : MonoBehaviour
{
    public MidiSequencer Sequencer;
    public CameraController CameraController;
    [Tooltip("Camera points where the wheel sets the tempo; empty = everywhere")]
    public CameraPoint[] ActivePoints = new CameraPoint[0];
    public Transform Lever;

    [Range(0.02f, 1f)]
    public float MinSpeed = 0.05f;
    [Range(1f, 4f)]
    public float MaxSpeed = 1.5f;
    [Tooltip("Change per scroll notch, in octaves of speed (0.25 = four notches to halve the tempo)")]
    public float OctavesPerNotch = 0.25f;
    [Tooltip("How quickly the speed follows the lever")]
    public float Smoothing = 8f;

    [Header("Lever")]
    [Tooltip("Lever angle at MinSpeed and MaxSpeed, in degrees around its local z axis")]
    public float SlowAngle = 55f;
    public float FastAngle = -25f;

    // True while the camera is at the pianola, so the wheel works.
    public bool IsActive { get; private set; }
    // Speed relative to the roll's own tempo, as it is playing now (follows the wheel smoothly).
    public float Speed => Mathf.Pow(2f, current);
    // Where Speed and the roll's own tempo sit between MinSpeed (0) and MaxSpeed (1), on the wheel's scale.
    public float Position => PositionOf(Speed);
    public float PositionOf(float speed) => Mathf.InverseLerp(Mathf.Log(MinSpeed, 2f), Mathf.Log(MaxSpeed, 2f), Mathf.Log(speed, 2f));

    // Lever position in octaves relative to "Normal" (speed 1).
    // The lever sits on whole notches, counted from "Normal" (notch 0), so scrolling back always lands
    // exactly on the roll's own tempo again, also after running into either end.
    int notch;
    float target => notch * OctavesPerNotch;
    float current;
    Quaternion leverRest;
    WelteRoll roll;

    int MinNotch => Mathf.CeilToInt(Mathf.Log(MinSpeed, 2f) / OctavesPerNotch - 1e-4f);
    int MaxNotch => Mathf.FloorToInt(Mathf.Log(MaxSpeed, 2f) / OctavesPerNotch + 1e-4f);

    void Start()
    {
        if (Lever)
            leverRest = Lever.localRotation;
        roll = Sequencer.Roll;
        notch = Mathf.Clamp(Mathf.RoundToInt(Mathf.Log(Mathf.Max(Sequencer.Speed, 0.01f), 2f) / OctavesPerNotch), MinNotch, MaxNotch);
        current = target;
    }

    void Update()
    {
        // A new roll plays at its own tempo again.
        if (Sequencer.Roll != roll)
        {
            roll = Sequencer.Roll;
            notch = 0;
            current = target;
        }

        var point = CameraController ? CameraController.CurrentPoint : null;
        IsActive = ActivePoints.Length == 0 || Array.IndexOf(ActivePoints, point) >= 0;

        float scroll = Input.mouseScrollDelta.y;
        bool overUI = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
        if (scroll != 0 && IsActive && !overUI)
        {
            notch = Mathf.Clamp(notch + Math.Sign(scroll), MinNotch, MaxNotch);
        }

        current = Mathf.Lerp(current, target, 1f - Mathf.Exp(-Smoothing * Time.unscaledDeltaTime));
        if (Mathf.Abs(current - target) < 0.001f)
            current = target;

        if (!Mathf.Approximately(Speed, Sequencer.Speed))
            Sequencer.Speed = Speed;

        if (Lever)
            Lever.localRotation = leverRest * Quaternion.Euler(0, 0, Mathf.Lerp(SlowAngle, FastAngle, Position));
    }
}
