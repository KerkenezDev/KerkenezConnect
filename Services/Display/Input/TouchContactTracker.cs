using System;
using System.Collections.Generic;
using KerkenezConnect.Services.Display.Protocol;

namespace KerkenezConnect.Services.Display.Input
{
    public enum LegalTouchTransition
    {
        Ignore = 0,
        Down = 1,
        Update = 2,
        Up = 3,
        Cancel = 4
    }

    public readonly record struct TrackedTouchAction(
        uint SlotId,
        LegalTouchTransition Transition,
        int LastX,
        int LastY);

    /// <summary>
    /// Enforces strict Win32 PT_TOUCH state-machine legality (DOWN -> UPDATE -> UP/CANCELED)
    /// across up to 10 contacts and coordinates host-side palm rejection while the stylus is in range.
    /// </summary>
    public sealed class TouchContactTracker
    {
        public const int MaxContacts = 10;
        public const long DefaultPalmGraceMs = 150;

        private readonly Dictionary<byte, (uint Slot, int LastX, int LastY)> _active = new();
        private readonly bool[] _slotInUse = new bool[MaxContacts];
        private bool _penInRange;
        private long _penExitTimeMs;
        private readonly long _palmGraceMs;

        public bool IsPenInRange => _penInRange;
        public int ActiveCount => _active.Count;

        public TouchContactTracker(long palmGraceMs = DefaultPalmGraceMs)
        {
            _palmGraceMs = Math.Max(0, palmGraceMs);
        }

        public bool IsPalmSuppressed(long nowMs)
        {
            if (_penInRange) return true;
            if (_penExitTimeMs > 0 && (nowMs - _penExitTimeMs) < _palmGraceMs) return true;
            return false;
        }

        /// <summary>
        /// Updates stylus hover/contact presence. When stylus enters range, returns cancel actions for all active touches.
        /// </summary>
        public List<TrackedTouchAction> NotifyPenState(bool inRange, long nowMs)
        {
            var canceled = new List<TrackedTouchAction>();
            if (inRange)
            {
                _penInRange = true;
                _penExitTimeMs = 0;
                DrainAllAsCancel(canceled);
            }
            else if (_penInRange)
            {
                _penInRange = false;
                _penExitTimeMs = nowMs;
            }
            return canceled;
        }

        public TrackedTouchAction ProcessTouch(byte pointerId, TouchInputAction action, int x, int y, long nowMs)
        {
            if (IsPalmSuppressed(nowMs))
            {
                if (_active.TryGetValue(pointerId, out var existing))
                {
                    ReleaseSlot(pointerId, existing.Slot);
                    return new TrackedTouchAction(existing.Slot, LegalTouchTransition.Cancel, existing.LastX, existing.LastY);
                }
                return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);
            }

            switch (action)
            {
                case TouchInputAction.Down:
                    if (_active.TryGetValue(pointerId, out var already))
                    {
                        // Duplicate DOWN -> treat as legal UPDATE
                        _active[pointerId] = (already.Slot, x, y);
                        return new TrackedTouchAction(already.Slot, LegalTouchTransition.Update, x, y);
                    }
                    int freeSlot = AllocateSlot();
                    if (freeSlot < 0) return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);
                    _active[pointerId] = ((uint)freeSlot, x, y);
                    return new TrackedTouchAction((uint)freeSlot, LegalTouchTransition.Down, x, y);

                case TouchInputAction.Move:
                    if (_active.TryGetValue(pointerId, out var activeMove))
                    {
                        _active[pointerId] = (activeMove.Slot, x, y);
                        return new TrackedTouchAction(activeMove.Slot, LegalTouchTransition.Update, x, y);
                    }
                    // Dropped DOWN packet -> synthesize legal DOWN so Win32 never rejects UPDATE
                    int synthSlot = AllocateSlot();
                    if (synthSlot < 0) return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);
                    _active[pointerId] = ((uint)synthSlot, x, y);
                    return new TrackedTouchAction((uint)synthSlot, LegalTouchTransition.Down, x, y);

                case TouchInputAction.Up:
                    if (_active.TryGetValue(pointerId, out var activeUp))
                    {
                        ReleaseSlot(pointerId, activeUp.Slot);
                        return new TrackedTouchAction(activeUp.Slot, LegalTouchTransition.Up, x, y);
                    }
                    return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);

                case TouchInputAction.Cancel:
                    if (_active.TryGetValue(pointerId, out var activeCancel))
                    {
                        ReleaseSlot(pointerId, activeCancel.Slot);
                        return new TrackedTouchAction(activeCancel.Slot, LegalTouchTransition.Cancel, activeCancel.LastX, activeCancel.LastY);
                    }
                    return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);

                default:
                    return new TrackedTouchAction(0, LegalTouchTransition.Ignore, x, y);
            }
        }

        public List<TrackedTouchAction> ReleaseAllAsCanceled()
        {
            var list = new List<TrackedTouchAction>(_active.Count);
            DrainAllAsCancel(list);
            return list;
        }

        private void DrainAllAsCancel(List<TrackedTouchAction> dest)
        {
            if (_active.Count == 0) return;
            foreach (var kv in _active)
            {
                _slotInUse[kv.Value.Slot] = false;
                dest.Add(new TrackedTouchAction(kv.Value.Slot, LegalTouchTransition.Cancel, kv.Value.LastX, kv.Value.LastY));
            }
            _active.Clear();
        }

        private int AllocateSlot()
        {
            for (int i = 0; i < MaxContacts; i++)
            {
                if (!_slotInUse[i])
                {
                    _slotInUse[i] = true;
                    return i;
                }
            }
            return -1;
        }

        private void ReleaseSlot(byte pointerId, uint slot)
        {
            _active.Remove(pointerId);
            if (slot < MaxContacts) _slotInUse[slot] = false;
        }
    }
}
