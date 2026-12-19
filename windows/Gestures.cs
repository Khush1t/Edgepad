// Gesture recognition: pure and platform-free, shared with tests/ (same logic as the macOS app).
using System;
using System.Collections.Generic;

namespace Edgepad;

public enum Zone { None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }
public enum Kind { SlideBegan, Slide, SlideEnded, DoubleTap }
public readonly record struct GestureEvent(Kind Kind, Zone Zone, double Value = 0); // Value: slide delta, or tap x

public static class Zones
{
    static readonly Zone[,] Grid =
        { { Zone.TopLeft, Zone.Top, Zone.TopRight }, { Zone.Left, Zone.None, Zone.Right }, { Zone.BottomLeft, Zone.Bottom, Zone.BottomRight } };
    public static readonly Zone[] Slots = { Zone.TopLeft, Zone.Top, Zone.TopRight, Zone.Left, Zone.Right, Zone.BottomLeft, Zone.BottomRight };

    /// x, y normalized 0..1 with y up; w = edge width.
    public static Zone At(double x, double y, double w) => Grid[y > 1 - w ? 0 : y < w ? 2 : 1, x < w ? 0 : x > 1 - w ? 2 : 1];
    public static bool IsEdge(this Zone z) => z is Zone.Left or Zone.Right or Zone.Top or Zone.Bottom;
    public static bool Horizontal(this Zone z) => z is Zone.Top or Zone.Bottom;
}

public sealed class GestureEngine
{
    public double EdgeWidth = 0.12;
    public bool Down { get; private set; }
    bool ignored, sliding;
    Zone zone;
    double sx, sy, st, lx, ly, moved;
    (Zone Zone, double T)? lastTap;

    /// One frame of touching fingers (normalized, y up). `suppress` ignores a touch that starts now (e.g. while typing).
    public List<GestureEvent> Feed(IReadOnlyList<(double X, double Y)> fingers, double t, bool suppress = false)
    {
        var events = new List<GestureEvent>();
        if (fingers.Count == 0) // lift
        {
            if (Down && !ignored)
            {
                if (sliding) events.Add(new(Kind.SlideEnded, zone));
                else if (zone != Zone.None && t - st < 0.3 && moved < 0.03)
                {
                    if (lastTap is { } p && p.Zone == zone && t - p.T < 0.5) { lastTap = null; events.Add(new(Kind.DoubleTap, zone, sx)); }
                    else lastTap = (zone, t);
                }
            }
            Down = false;
            return events;
        }
        var (x, y) = fingers[0];
        if (!Down) // touch down
        {
            Down = true; sliding = false; ignored = fingers.Count > 1 || suppress;
            if (suppress) lastTap = null;
            (sx, sy, st, lx, ly, moved) = (x, y, t, x, y, 0);
            zone = Zones.At(x, y, EdgeWidth);
            return events;
        }
        if (ignored) return events;
        if (fingers.Count > 1) { ignored = true; if (sliding) events.Add(new(Kind.SlideEnded, zone)); return events; }
        moved = Math.Max(moved, Math.Sqrt((x - sx) * (x - sx) + (y - sy) * (y - sy)));
        bool h = zone.Horizontal();
        if (sliding)
        {
            double d = h ? x - lx : y - ly;
            (lx, ly) = (x, y);
            if (d != 0) events.Add(new(Kind.Slide, zone, d));
            return events;
        }
        if (!zone.IsEdge()) return events;
        double along = h ? x - sx : y - sy, across = h ? y - sy : x - sx;
        if (Math.Abs(along) > 0.03 && Math.Abs(along) > 2 * Math.Abs(across))
        {
            sliding = true; (lx, ly) = (x, y);
            events.Add(new(Kind.SlideBegan, zone));
            events.Add(new(Kind.Slide, zone, along));
        }
        else if (Math.Abs(across) > 0.03) ignored = true; // ordinary pointer move off the edge
        return events;
    }
}
