namespace SparkyEdit.Mcp.Creator;

using System;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Translates familiar Shadertoy GLSL or HLSL <c>mainImage</c> shaders into SparkyEdit's native
/// <c>float4 Effect(EffectInput e)</c> HLSL contract while leaving native SparkyEdit shaders untouched.
/// </summary>
internal static class ShadertoyAdapter
{
    private static readonly Regex MainImageVoid = new(@"\bvoid\s+mainImage\s*\(", RegexOptions.Compiled);
    private static readonly Regex MainImageRet = new(@"\b(?:float4|vec4)\s+mainImage\s*\(", RegexOptions.Compiled);
    private static readonly Regex GlslHints = new(@"\b(?:vec[234]|ivec[234]|mat[234]|mix|fract|inversesqrt|texture)\b", RegexOptions.Compiled);

    public static bool NeedsTranslation(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        if (code.Contains("Effect(", StringComparison.Ordinal) || code.Contains("sparky:multipass", StringComparison.Ordinal))
            return false;
        return MainImageVoid.IsMatch(code) || MainImageRet.IsMatch(code);
    }

    public static string Translate(string code)
    {
        if (!NeedsTranslation(code))
            return code;

        bool isVoid = MainImageVoid.IsMatch(code);
        bool isGlsl = isVoid || GlslHints.IsMatch(code);

        string body = code;
        if (isGlsl)
        {
            body = Regex.Replace(body, @"\bvec([234])\b", "float$1");
            body = Regex.Replace(body, @"\bivec([234])\b", "int$1");
            body = Regex.Replace(body, @"\bmat2\b", "float2x2");
            body = Regex.Replace(body, @"\bmat3\b", "float3x3");
            body = Regex.Replace(body, @"\bmat4\b", "float4x4");
            body = Regex.Replace(body, @"\bmix\s*\(", "lerp(");
            body = Regex.Replace(body, @"\bfract\s*\(", "frac(");
            body = Regex.Replace(body, @"\binversesqrt\s*\(", "rsqrt(");
            body = Regex.Replace(body, @"\btexture\s*\(\s*iChannel0\s*,", "Fetch(");
            body = Regex.Replace(body, @"\b(?:in|out|inout)\s+(?=float|int|bool)", m => m.Value);
        }

        var sb = new StringBuilder();
        sb.AppendLine("// Translated from Shadertoy mainImage by ShadertoyAdapter");
        sb.AppendLine("static float iTime;");
        sb.AppendLine("static float3 iResolution;");
        sb.AppendLine("static int iFrame;");
        sb.AppendLine("static float4 iMouse;");
        sb.AppendLine("float sp_mod(float x, float y) { return x - y * floor(x / y); }");
        sb.AppendLine("float2 sp_mod(float2 x, float2 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float3 sp_mod(float3 x, float3 y) { return x - y * floor(x / y); }");
        sb.AppendLine("float4 sp_mod(float4 x, float4 y) { return x - y * floor(x / y); }");
        sb.AppendLine("#define mod sp_mod");
        sb.AppendLine();
        sb.AppendLine(body);
        sb.AppendLine();
        sb.AppendLine("float4 Effect(EffectInput e)");
        sb.AppendLine("{");
        sb.AppendLine("    iTime = e.time;");
        sb.AppendLine("    iResolution = float3(1080.0 * e.aspect, 1080.0, 1.0);");
        sb.AppendLine("    iFrame = (int)(e.time * 24.0);");
        sb.AppendLine("    iMouse = float4(0.0, 0.0, 0.0, 0.0);");
        sb.AppendLine("    float2 fragCoord = float2(e.uv.x * iResolution.x, (1.0 - e.uv.y) * iResolution.y);");
        if (isVoid)
        {
            sb.AppendLine("    float4 fragColor = float4(0.0, 0.0, 0.0, 1.0);");
            sb.AppendLine("    mainImage(fragColor, fragCoord);");
            sb.AppendLine("    return fragColor;");
        }
        else
        {
            sb.AppendLine("    return mainImage(fragCoord);");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }
}
