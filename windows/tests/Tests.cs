// Gesture engine checks: `dotnet run --project windows/tests` (runs on any OS).
using System;
using System.Collections.Generic;
using System.Linq;
using Edgepad;

static List<GestureEvent> Run((double T, (double X, double Y)[] F)[] frames, bool typing = false)
{
    var e = new GestureEngine();
    return frames.SelectMany(f => e.Feed(f.F, f.T, typing)).ToList();
}
static void Expect(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) Environment.Exit(1); }

var none = Array.Empty<(double, double)>();
var tapTR = new[] { (0.0, new[] { (0.95, 0.95) }), (0.1, none), (0.3, new[] { (0.95, 0.95) }), (0.4, none) };

var slide = Run(new[] { (0.0, new[] { (0.05, 0.3) }), (0.05, new[] { (0.05, 0.35) }), (0.1, new[] { (0.05, 0.5) }), (0.2, none) });
Expect(slide[0] == new GestureEvent(Kind.SlideBegan, Zone.Left) && slide[^1].Kind == Kind.SlideEnded
       && Math.Abs(slide.Where(e => e.Kind == Kind.Slide).Sum(e => e.Value) - 0.2) < 1e-9, "left-edge slide up = +0.2");
Expect(Run(tapTR).SequenceEqual(new[] { new GestureEvent(Kind.DoubleTap, Zone.TopRight, 0.95) }), "double-tap top-right corner");
Expect(Run(tapTR, typing: true).Count == 0, "double-tap while typing is ignored");
Expect(Run(new[] { (0.0, new[] { (0.03, 0.5) }), (0.1, none), (0.3, new[] { (0.03, 0.5) }), (0.4, none) })
       .SequenceEqual(new[] { new GestureEvent(Kind.DoubleTap, Zone.Left, 0.03) }), "double-tap left edge");
Expect(Run(new[] { (0.0, new[] { (0.95, 0.95) }), (0.1, none), (1.0, new[] { (0.95, 0.95) }), (1.1, none) }).Count == 0, "slow double tap does nothing");
Expect(Run(new[] { (0.0, new[] { (0.05, 0.5) }), (0.05, new[] { (0.2, 0.52) }), (0.1, new[] { (0.3, 0.5) }), (0.2, none) }).Count == 0, "pointer move off the edge is ignored");
Expect(Run(new[] { (0.0, new[] { (0.05, 0.3), (0.3, 0.3) }), (0.1, new[] { (0.05, 0.6), (0.3, 0.6) }), (0.2, none) }).Count == 0, "two-finger scroll is ignored");
Expect(Run(new[] { (0.0, new[] { (0.5, 0.5) }), (0.1, none), (0.2, new[] { (0.5, 0.5) }), (0.3, none) }).Count == 0, "double tap in the middle is ignored");
