using System;

namespace GameViewer.Core.Logic
{
    // Pure client-side visual timing. No server input, movement, damage or cooldown changes.
    public static class CombatVisualTiming
    {
        public static byte BasicKind(bool player, uint template, float distanceSquared)
        {
            if (player)
            {
                if (template == 2 || template == 3) return 2;
                if (template == 1 || template == 4) return 0;
            }
            return float.IsFinite(distanceSquared) && distanceSquared > 16f ? (byte)2 : (byte)0;
        }

        // Short critical impulses are rate limited independently of existing heavy/boss feedback.
        public static bool FeedbackReady(long now, long last) => now >= last && now-last >= 180;
        public static float ShakeAttackEnvelope(long age) => Math.Clamp(age / 18f, 0f, 1f);

        // Continuous monotone clip remap, with continuous velocity at the contact knot.
        // Preserve the existing contact landmark (32% of the visual timeline).
        // secant harmonic mean gives the common positive derivative at the knot.
        public static float ContactPhase(float u, float contact)
        {
            if (!float.IsFinite(u)) return 0f;
            u = Math.Clamp(u,0f,1f);
            if (!float.IsFinite(contact) || contact < 0.15f || contact > 0.65f) return u;
            const float target=0.32f;
            float c=Math.Clamp(contact,0.22f,0.48f);
            float a=c/target,b=(1f-c)/(1f-target),m=2f*a*b/(a+b);
            return u<=target ? Segment(0f,c,a,m,u/target,target)
                : Segment(c,1f,m,b,(u-target)/(1f-target),1f-target);
        }

        private static float Segment(float a,float b,float da,float db,float t,float width)
        {
            float t2=t*t,t3=t2*t;
            return Math.Clamp((2*t3-3*t2+1)*a+(t3-2*t2+t)*width*da
                +(-2*t3+3*t2)*b+(t3-t2)*width*db,a,b);
        }

        // Landing squash only after landing; vanishes at both edges.
        public static float LandingCompression(float phase)
        {
            if (!float.IsFinite(phase) || phase<=0.70f || phase>=0.98f) return 0f;
            return MathF.Sin(MathF.PI*(phase-0.70f)/0.28f);
        }
    }
}
