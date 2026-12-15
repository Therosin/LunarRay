using System.Numerics;

namespace LunarRay.Core.Renderer;

public static class ShadowAnchorMath
{
    public static bool ShouldRepositionAnchor(Vector3 cameraPosition, Vector3 anchor, Vector3 right, Vector3 lightUp, Vector3 dir, float span, float texel, float dist)
    {
        float halfSpan = span * 0.5f;
        float guard = MathF.Max(texel * 8f, span * 0.15f);
        float depthGuard = dist;
        float camR = Vector3.Dot(cameraPosition, right);
        float camU = Vector3.Dot(cameraPosition, lightUp);
        float camD = Vector3.Dot(cameraPosition, dir);
        float ancR = Vector3.Dot(anchor, right);
        float ancU = Vector3.Dot(anchor, lightUp);
        float ancD = Vector3.Dot(anchor, dir);
        float dR = MathF.Abs(camR - ancR);
        float dU = MathF.Abs(camU - ancU);
        float dD = MathF.Abs(camD - ancD);
        return dR > halfSpan - guard || dU > halfSpan - guard || dD > depthGuard;
    }

    public static Vector3 SnapAnchor(Vector3 focusPosition, Vector3 right, Vector3 lightUp, Vector3 dir, float texel)
    {
        float aR = MathF.Floor(Vector3.Dot(focusPosition, right) / texel) * texel;
        float aU = MathF.Floor(Vector3.Dot(focusPosition, lightUp) / texel) * texel;
        float aD = MathF.Floor(Vector3.Dot(focusPosition, dir) / texel) * texel;
        return (right * aR) + (lightUp * aU) + (dir * aD);
    }
}