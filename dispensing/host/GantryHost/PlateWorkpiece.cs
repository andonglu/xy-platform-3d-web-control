using System.Text;
using DispenseHost.Net;
using DispenseHost.PathPlan;

namespace GantryHost;

/// <summary>三轴龙门点胶机的工作台平板工件 (内置, 无需外部 CAD 文件): 120×80×6mm, 底面 z=0</summary>
public static class PlateWorkpiece
{
    public const string ModelId = "mdl-gantry-plate";
    public const string FileName = "gantry-plate-120x80x6.stl";

    private static byte[]? _cached;

    public static ModelAsset Asset()
    {
        _cached ??= BuildBinaryStl();
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_cached)).ToLowerInvariant();
        return new ModelAsset(ModelId, FileName, "mm", sha, Convert.ToBase64String(_cached));
    }

    private static byte[] BuildBinaryStl()
    {
        const float W = 120f, D = 80f, H = 6f;   // X 宽 / Y 深 / Z 高
        var tris = new List<(float[] N, float[][] V)>();

        void Tri(float[] n, float[] a, float[] b, float[] c) => tris.Add((n, new[] { a, b, c }));
        float[] P(float x, float y, float z) => new[] { x, y, z };

        // 8 个角点
        var v = new[]
        {
            P(-W/2, -D/2, 0), P(W/2, -D/2, 0), P(W/2, D/2, 0), P(-W/2, D/2, 0),
            P(-W/2, -D/2, H), P(W/2, -D/2, H), P(W/2, D/2, H), P(-W/2, D/2, H),
        };
        int[][] faces =
        {
            new[] { 4, 5, 6, 7 },  // 顶 +Z
            new[] { 0, 3, 2, 1 },  // 底 -Z
            new[] { 0, 1, 5, 4 },  // 前 -Y
            new[] { 1, 2, 6, 5 },  // 右 +X
            new[] { 2, 3, 7, 6 },  // 后 +Y
            new[] { 3, 0, 4, 7 },  // 左 -X
        };
        float[][] normals =
        {
            P(0, 0, 1), P(0, 0, -1), P(0, -1, 0), P(1, 0, 0), P(0, 1, 0), P(-1, 0, 0),
        };
        for (int f = 0; f < faces.Length; f++)
        {
            var q = faces[f];
            var n = normals[f];
            Tri(n, v[q[0]], v[q[1]], v[q[2]]);
            Tri(n, v[q[0]], v[q[2]], v[q[3]]);
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[80], 0, 80);                       // 头
        ms.Write(BitConverter.GetBytes((uint)tris.Count), 0, 4);
        foreach (var (n, vv) in tris)
        {
            foreach (var f in n) WriteF(ms, f);
            foreach (var pt in vv)
                foreach (var f in pt) WriteF(ms, f);
            ms.WriteByte(0); ms.WriteByte(0);                // attribute byte count
        }
        return ms.ToArray();

        static void WriteF(MemoryStream ms, float f)
        {
            var b = BitConverter.GetBytes(f);
            ms.Write(b, 0, 4);
        }
    }
}
