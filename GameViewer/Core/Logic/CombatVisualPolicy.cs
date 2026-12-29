using System;

namespace GameViewer.Core.Logic
{
    public static class CombatVisualPolicy
    {
        public const int ChainWindowMs=950;
        public const int ParticleBatchCapacity=1024;
        public static byte NextChain(byte previous,long now,long last)
        {
            if(previous==0 || now<last || now-last>ChainWindowMs) return 1;
            return (byte)Math.Min(3,previous+1);
        }
        public static int ExtraAccents(byte chain) => Math.Clamp((int)chain-1,0,2);
        public static byte BossPhase(int phase) => (byte)Math.Clamp(phase,1,4);
        public static int PhaseAccents(byte phase) => Math.Clamp((int)phase-1,0,3);
        public static bool OutsideParticle(float left,float top,float right,float bottom,float dx,float dy,int width,int height)
        {
            if(!float.IsFinite(left+dx) || !float.IsFinite(top+dy) ||
                !float.IsFinite(right+dx) || !float.IsFinite(bottom+dy)) return false;
            return right+dx < -2f || bottom+dy < -2f || left+dx > width+2f || top+dy > height+2f;
        }
        // CPU mirror of the analytic shader profile, used for regression checks.
        public static float GlowFalloff(float radius)
        {
            if(!float.IsFinite(radius)) return 0f;
            return Math.Clamp(1f-radius*(32f/31f),0f,1f);
        }
    }
}
