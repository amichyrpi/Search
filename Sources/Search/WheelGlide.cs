namespace Search.Core;

/// <summary>Critically damped mouse-wheel travel in CSS pixels, matching WheelGlide.swift.</summary>
public static class WheelGlide
{
    public const double Line = 40;
    public const double Tau = 0.024;
    // Prime the spring with one 60 Hz frame. The first dispatch moves even
    // a one-line notch by six pixels, without adding distance to the gesture.
    public const double FirstStep = 1.0 / 60;
    private const double MinFrame = 1.0 / 240;
    private const double MaxFrame = 1.0 / 30;

    public readonly record struct Delta(double X, double Y);
    public readonly record struct Frame(int X, int Y, bool Settled);

    // Precision devices supply their own motion. A negative Windows line setting means page-at-a-time.
    public static Delta? Travel(int delta, int lines, bool enabled, bool precise, bool modified, bool horizontal,
        bool reduceMotion)
    {
        if (!enabled || precise || modified || reduceMotion || delta == 0 || delta % 120 != 0 || lines is <= 0 or > 100)
            return null;
        var pixels = -delta / 120.0 * lines * Line;
        return horizontal ? new(pixels, 0) : new(0, pixels);
    }

    public sealed class Spring
    {
        private Axis x;
        private Axis y;
        private bool hasNewInput;

        public void Add(Delta delta)
        {
            hasNewInput = true;
            x.Add(delta.X);
            y.Add(delta.Y);
        }

        public Frame Step(double seconds, double inputAge = 0)
        {
            // A stall before input must not front-load a fresh notch. Time
            // spent waiting for the page *after* input belongs to the spring.
            // The closed-form solution can catch up without replaying frames.
            var limit = hasNewInput ? Math.Max(MaxFrame, inputAge) : .25;
            var dt = Math.Clamp(seconds, MinFrame, Math.Min(.25, limit));
            hasNewInput = false;
            const double frequency = 1 / Tau;
            var decay = Math.Exp(-frequency * dt);
            x.Step(dt, frequency, decay);
            y.Step(dt, frequency, decay);
            var settled = x.Settled && y.Settled;
            return new(x.Emit(settled), y.Emit(settled), settled);
        }

        private struct Axis
        {
            private double target;
            private double moved;
            private double velocity;
            private double sent;

            // Snap the last half pixel, including fractional targets after a
            // reversal. Don't schedule more frames just to decay velocity.
            internal readonly bool Settled => Math.Abs(target - moved) < .5;

            internal void Add(double distance)
            {
                if ((target - moved) * distance < 0)
                {
                    target = moved;
                    velocity = 0;
                }
                target += distance;
            }

            internal void Step(double dt, double frequency, double decay)
            {
                var displacement = moved - target;
                var c = velocity + frequency * displacement;
                moved = target + (displacement + c * dt) * decay;
                velocity = (velocity - frequency * c * dt) * decay;
            }

            internal int Emit(bool settled)
            {
                if (settled)
                {
                    moved = target;
                    velocity = 0;
                }
                var rounded = Math.Round(moved, MidpointRounding.AwayFromZero);
                var pixels = (int)(rounded - sent);
                sent = rounded;
                return pixels;
            }
        }
    }
}
