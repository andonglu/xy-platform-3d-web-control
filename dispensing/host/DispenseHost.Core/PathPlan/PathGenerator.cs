using DispenseHost.CadImport;

namespace DispenseHost.PathPlan;

/// <summary>
/// 模型空间变换: 用户设定位置/旋转/缩放, 生成变换矩阵应用到网格。
/// </summary>
public sealed class ModelTransform
{
    /// <summary>平移 (mm)</summary>
    public Point3D Position { get; set; } = new(0, 0, 0);

    /// <summary>旋转角度 (度): 绕 X/Y/Z 轴</summary>
    public Point3D RotationDeg { get; set; } = new(0, 0, 0);

    /// <summary>缩放</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>应用到点: 缩放 → Rx/Ry/Rz → 平移</summary>
    public Point3D Apply(Point3D p)
    {
        var r = Rotate(new Point3D(p.X * Scale, p.Y * Scale, p.Z * Scale));
        return new Point3D(r.X + Position.X, r.Y + Position.Y, r.Z + Position.Z);
    }

    /// <summary>P9: 法向只旋转并单位化, 不受平移和缩放影响</summary>
    public Point3D ApplyNormal(Point3D normal) => Rotate(normal).Normalize();

    private Point3D Rotate(Point3D p)
    {
        double sx = p.X, sy = p.Y, sz = p.Z;
        double rx = RotationDeg.X * Math.PI / 180;
        double ry = RotationDeg.Y * Math.PI / 180;
        double rz = RotationDeg.Z * Math.PI / 180;
        (sy, sz) = (sy * Math.Cos(rx) - sz * Math.Sin(rx), sy * Math.Sin(rx) + sz * Math.Cos(rx));
        (sx, sz) = (sx * Math.Cos(ry) + sz * Math.Sin(ry), -sx * Math.Sin(ry) + sz * Math.Cos(ry));
        (sx, sy) = (sx * Math.Cos(rz) - sy * Math.Sin(rz), sx * Math.Sin(rz) + sy * Math.Cos(rz));
        return new Point3D(sx, sy, sz);
    }

    /// <summary>应用到整个网格</summary>
    public Mesh ApplyTo(Mesh mesh)
    {
        var result = new Mesh();
        foreach (var tri in mesh.Triangles)
            result.Triangles.Add(new Triangle(ApplyNormal(tri.Normal), Apply(tri.V0), Apply(tri.V1), Apply(tri.V2)));
        return result;
    }
}

/// <summary>P9: T_M_C = T_M_F × T_F_C; 网格、路径和预览共用同一组合顺序</summary>
public static class WorkpieceTransform
{
    public static Point3D Apply(Point3D point, Pose3D fixture, Pose3D placement, double scale = 1)
        => fixture.ToTransform().Apply(placement.ToTransform(scale).Apply(point));

    public static Point3D ApplyNormal(Point3D normal, Pose3D fixture, Pose3D placement, bool flip = false)
    {
        var n = fixture.ToTransform().ApplyNormal(placement.ToTransform().ApplyNormal(normal));
        return flip ? n * -1 : n;
    }

    public static Mesh Apply(Mesh mesh, Pose3D fixture, Pose3D placement, double scale = 1, bool flip = false)
    {
        var result = new Mesh();
        foreach (var tri in mesh.Triangles)
            result.Triangles.Add(new Triangle(
                ApplyNormal(tri.Normal, fixture, placement, flip),
                Apply(tri.V0, fixture, placement, scale),
                Apply(tri.V1, fixture, placement, scale),
                Apply(tri.V2, fixture, placement, scale)));
        return result;
    }

    public static SurfacePath Apply(SurfacePath path, Pose3D fixture, Pose3D placement, double scale = 1, bool flip = false)
        => new(path.Points.Select(p => Apply(p, fixture, placement, scale)).ToList(),
            path.Normals.Select(n => ApplyNormal(n, fixture, placement, flip)).ToList());
}

/// <summary>P6: 曲面加工路径, 每个路径点携带同位置的单位法向</summary>
public sealed record SurfacePath(List<Point3D> Points, List<Point3D> Normals);

/// <summary>
/// 点胶路径生成器: 从变换后的网格提取边界边, 串成连续路径。
/// 可选: 等高线切片 (Z 分层) / 边界轮廓 / 投影到 XY 平面。
/// </summary>
public sealed class PathGenerator
{
    /// <summary>
    /// 从网格边界边生成点胶路径 (3D 折线)。
    /// 自动串接相邻边形成连续路径。
    /// </summary>
    /// <param name="mesh">变换后的网格</param>
    /// <param name="zOffset">Z 方向偏移 (点胶高度补偿)</param>
    /// <param name="simplifyTol">简化容差 (mm), 0 = 不简化</param>
    public List<List<Point3D>> GenerateBoundaryPaths(Mesh mesh, double zOffset = 0, double simplifyTol = 0.1)
    {
        var edges = mesh.GetBoundaryEdges();
        if (edges.Count == 0) return new List<List<Point3D>>();

        // 串接相邻边
        var chains = ChainEdges(edges);

        // 简化 + Z 偏移
        var result = new List<List<Point3D>>();
        foreach (var chain in chains)
        {
            var simplified = simplifyTol > 0 ? Simplify(chain, simplifyTol) : chain;
            var offset = simplified.Select(p => new Point3D(p.X, p.Y, p.Z + zOffset)).ToList();
            if (offset.Count >= 2)
                result.Add(offset);
        }
        return result;
    }

    /// <summary>
    /// 等高线切片: 在指定 Z 高度切网格, 生成 2D 截面轮廓。
    /// 用于分层点胶 (如 Z 方向多层涂胶)。
    /// </summary>
    public List<List<Point3D>> GenerateSlice(Mesh mesh, double zHeight)
        => SliceAt(mesh, zHeight);

    /// <summary>
    /// 多 Z 分层切片: 在 [zStart, zEnd] 区间按 dz 步距逐层切网格。
    /// 每层轮廓串成"下降→涂胶→抬升"的步骤序列即可模拟 3D 打印式涂胶/围坝填角。
    /// 返回按层分组的轮廓链 (Z 从低到高)。
    /// </summary>
    public List<(double Z, List<List<Point3D>> Chains)> GenerateLayeredSlice(
        Mesh mesh, double zStart, double zEnd, double dz)
    {
        if (dz <= 0) throw new ArgumentException("dz 必须大于 0", nameof(dz));
        var layers = new List<(double Z, List<List<Point3D>> Chains)>();
        for (double z = zStart; z <= zEnd + 1e-9; z += dz)
            layers.Add((Math.Round(z, 6), SliceAt(mesh, z)));
        return layers;
    }

    /// <summary>
    /// P6/P8: STL 曲面 → 等高层加工路径 + 逐点法向。
    /// 法向按顶点绕序重建; 可等弧长重采样并在路径邻域内平滑法向。
    /// pointSpacing=0 / normalSmoothPasses=0 时保持 P6 原始输出。
    /// </summary>
    public List<SurfacePath> GenerateSurfacePaths(
        Mesh mesh, double zStart, double zEnd, double dz, double normalOffset = 0,
        double pointSpacing = 0, int normalSmoothPasses = 0, double normalSmoothStrength = 0.5)
    {
        if (dz <= 0) throw new ArgumentException("dz 必须大于 0", nameof(dz));
        if (pointSpacing < 0) throw new ArgumentException("布点间距不能小于 0", nameof(pointSpacing));
        if (normalSmoothPasses < 0) throw new ArgumentException("平滑次数不能小于 0", nameof(normalSmoothPasses));
        if (normalSmoothStrength is < 0 or > 1)
            throw new ArgumentException("平滑强度必须在 0~1 之间", nameof(normalSmoothStrength));

        var result = new List<SurfacePath>();
        for (double z = zStart; z <= zEnd + 1e-9; z += dz)
        {
            var segments = SliceSegmentsAt(mesh, z);
            var chains = ChainTaggedEdges(segments);
            foreach (var chain in chains)
            {
                if (chain.Count < 2) continue;
                var normals = chain.Select(p => p.Tag).ToList();
                var points = chain.Select(p => p.Point + p.Tag * normalOffset).ToList();
                var path = new SurfacePath(points, normals);
                if (pointSpacing > 0) path = ResampleSurfacePath(path, pointSpacing);
                if (normalSmoothPasses > 0 && normalSmoothStrength > 0)
                    path = SmoothSurfaceNormals(path, normalSmoothPasses, normalSmoothStrength);
                result.Add(path);
            }
        }
        return result;
    }

    /// <summary>
    /// P9: 按人工区域来源生成机器坐标路径。传入网格必须已经完成工件/夹具变换，
    /// 面区域取其三角面子集边界，Edges 串接选中的唯一边，Boundary 取整个网格边界，Slice 继续走原等高层算法。
    /// </summary>
    public List<SurfacePath> GenerateRegionPaths(Mesh mesh, RegionSource source, SurfaceProjectSettings settings)
    {
        if (mesh.Triangles.Count == 0) throw new InvalidDataException("区域模型为空");
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (settings.LayerHeight <= 0 || settings.Feed <= 0 || settings.PointSpacing < 0
            || settings.NormalSmoothPasses < 0 || settings.NormalSmoothStrength is < 0 or > 1
            || settings.MaxPoseStepDeg is < 1 or > 30 || settings.ZEnd < settings.ZStart)
            throw new InvalidDataException("区域切片、进给、布点或法向参数无效");

        if (source.Kind.Equals("Slice", StringComparison.OrdinalIgnoreCase))
            return GenerateSurfacePaths(mesh, settings.ZStart, settings.ZEnd, settings.LayerHeight,
                settings.NormalOffset, settings.PointSpacing, settings.NormalSmoothPasses,
                settings.NormalSmoothStrength);

        List<List<Point3D>> chains;
        Mesh normalMesh;
        if (source.Kind.Equals("Edges", StringComparison.OrdinalIgnoreCase))
        {
            var uniqueEdges = GetUniqueEdges(mesh);
            if (source.Indices.Length == 0 || source.Indices.Any(i => i < 0 || i >= uniqueEdges.Count))
                throw new InvalidDataException("Edges 区域为空或包含超出模型范围的唯一边索引");
            var selectedEdges = source.Indices.Distinct().Select(i => uniqueEdges[i]).ToList();
            // 任意唯一边（包括内部边）都复用现有边串接算法，法向来自完整原始网格。
            chains = ChainEdges(selectedEdges);
            normalMesh = mesh;
        }
        else
        {
            Mesh selected;
            if (source.Kind.Equals("Boundary", StringComparison.OrdinalIgnoreCase))
            {
                if (source.Indices.Length != 0) throw new InvalidDataException("Boundary 区域不应包含边索引");
                selected = mesh;
            }
            else if (source.Kind.Equals("Faces", StringComparison.OrdinalIgnoreCase))
            {
                if (source.Indices.Length == 0) throw new InvalidDataException("Faces 区域至少需要一个三角面");
                if (source.Indices.Any(i => i < 0 || i >= mesh.Triangles.Count))
                    throw new InvalidDataException("Faces 区域包含超出模型范围的三角面索引");
                selected = new Mesh();
                foreach (int index in source.Indices.Distinct()) selected.Triangles.Add(mesh.Triangles[index]);
            }
            else throw new InvalidDataException($"不支持的区域来源: {source.Kind}");

            // 边界串接完全复用 P6 实现，随后为边界顶点恢复来源面的平均单位法向。
            chains = GenerateBoundaryPaths(selected, zOffset: 0, simplifyTol: 0.1);
            normalMesh = selected;
        }

        var vertexNormals = BuildVertexNormals(normalMesh);
        var result = new List<SurfacePath>();
        foreach (var chain in chains)
        {
            var points = new List<Point3D>(chain.Count);
            var normals = new List<Point3D>(chain.Count);
            foreach (var point in chain)
            {
                if (!vertexNormals.TryGetValue(VertexKey(point), out var normal) || normal.Length < 1e-9)
                    throw new InvalidDataException("区域边界存在零法向，无法生成五轴路径");
                normal = normal.Normalize();
                normals.Add(normal);
                points.Add(point + normal * settings.NormalOffset);
            }
            if (points.Count < 2) continue;
            var path = new SurfacePath(points, normals);
            if (settings.PointSpacing > 0) path = ResampleSurfacePath(path, settings.PointSpacing);
            if (settings.NormalSmoothPasses > 0 && settings.NormalSmoothStrength > 0)
                path = SmoothSurfaceNormals(path, settings.NormalSmoothPasses, settings.NormalSmoothStrength);
            result.Add(path);
        }
        if (result.Count == 0) throw new InvalidDataException("选中区域没有可用边或边界（闭合实体请选择 Faces 子集或 Slice）");
        return result;
    }

    private static Dictionary<string, Point3D> BuildVertexNormals(Mesh mesh)
    {
        var sums = new Dictionary<string, Point3D>();
        foreach (var tri in mesh.Triangles)
        {
            // 与 SliceSegmentsAt 一致: 网格法向优先 (支持全局法向反向), 叉积仅兜底
            var normal = tri.Normal.Length >= 1e-9
                ? tri.Normal.Normalize()
                : Point3D.Cross(tri.V1 - tri.V0, tri.V2 - tri.V0).Normalize();
            if (normal.Length < 1e-9) normal = tri.Normal.Normalize();
            foreach (var vertex in new[] { tri.V0, tri.V1, tri.V2 })
            {
                string key = VertexKey(vertex);
                sums[key] = sums.TryGetValue(key, out var sum) ? sum + normal : normal;
            }
        }
        return sums;
    }

    private static string VertexKey(Point3D p) => $"{p.X:F4},{p.Y:F4},{p.Z:F4}";

    /// <summary>
    /// 按三角面遍历顺序建立稳定唯一边表；正反方向共享同一条边，索引供 RegionSource.Edges 和画布拾取共用。
    /// </summary>
    public static List<(Point3D A, Point3D B)> GetUniqueEdges(Mesh mesh)
    {
        var edges = new Dictionary<string, (Point3D A, Point3D B)>();
        foreach (var tri in mesh.Triangles)
            foreach (var (a, b) in new[] { (tri.V0, tri.V1), (tri.V1, tri.V2), (tri.V2, tri.V0) })
            {
                if (Dist(a, b) < 1e-9) continue;
                string ka = VertexKey(a), kb = VertexKey(b);
                string key = string.CompareOrdinal(ka, kb) <= 0 ? ka + "|" + kb : kb + "|" + ka;
                edges.TryAdd(key, (a, b));
            }
        return edges.Values.ToList();
    }

    /// <summary>P8: 按弧长等距重采样, 保留首尾点; 相邻法向同步线性插值后归一化</summary>
    public static SurfacePath ResampleSurfacePath(SurfacePath path, double spacing)
    {
        if (spacing <= 0) throw new ArgumentException("布点间距必须大于 0", nameof(spacing));
        if (path.Points.Count != path.Normals.Count) throw new ArgumentException("路径点与法向数量不一致", nameof(path));
        if (path.Points.Count < 2) return path;

        var cumulative = new double[path.Points.Count];
        for (int i = 1; i < cumulative.Length; i++)
            cumulative[i] = cumulative[i - 1] + (path.Points[i] - path.Points[i - 1]).Length;
        double total = cumulative[^1];
        if (total < 1e-9) return path;

        int intervals = Math.Max(1, (int)Math.Ceiling(total / spacing));
        var points = new List<Point3D>(intervals + 1);
        var normals = new List<Point3D>(intervals + 1);
        int segment = 0;
        for (int i = 0; i <= intervals; i++)
        {
            double distance = total * i / intervals;
            while (segment < cumulative.Length - 2 && cumulative[segment + 1] < distance - 1e-12)
                segment++;
            double length = cumulative[segment + 1] - cumulative[segment];
            double t = length < 1e-12 ? 0 : Math.Clamp((distance - cumulative[segment]) / length, 0, 1);
            points.Add(path.Points[segment] + (path.Points[segment + 1] - path.Points[segment]) * t);
            var normal = path.Normals[segment] * (1 - t) + path.Normals[segment + 1] * t;
            normals.Add(normal.Normalize());
        }
        return new SurfacePath(points, normals);
    }

    /// <summary>P8: 沿单条路径做保向邻域平均, 闭合路径跨首尾平滑且不会把法向翻到反面</summary>
    public static SurfacePath SmoothSurfaceNormals(SurfacePath path, int passes = 2, double strength = 0.5)
    {
        if (passes < 0) throw new ArgumentException("平滑次数不能小于 0", nameof(passes));
        if (strength is < 0 or > 1) throw new ArgumentException("平滑强度必须在 0~1 之间", nameof(strength));
        if (path.Points.Count != path.Normals.Count) throw new ArgumentException("路径点与法向数量不一致", nameof(path));
        int count = path.Normals.Count;
        if (count < 2 || passes == 0 || strength == 0) return path;

        var current = path.Normals.Select(n => n.Normalize()).ToList();
        bool closed = (path.Points[0] - path.Points[^1]).Length < 1e-6;
        for (int pass = 0; pass < passes; pass++)
        {
            var next = new List<Point3D>(count);
            for (int i = 0; i < count; i++)
            {
                int prev = i > 0 ? i - 1 : closed ? count - 2 : i;
                int following = i < count - 1 ? i + 1 : closed ? 1 : i;
                var neighbor = (current[prev] + current[following]).Normalize();
                var candidate = (current[i] * (1 - strength) + neighbor * strength).Normalize();
                // 大折角或反向面不参与平滑, 防止平均向量把刀具姿态翻到另一侧
                next.Add(candidate.Length > 1e-9 && Point3D.Dot(candidate, current[i]) >= 0 ? candidate : current[i]);
            }
            if (closed) next[^1] = next[0];
            current = next;
        }
        return new SurfacePath(path.Points, current);
    }

    private List<List<Point3D>> SliceAt(Mesh mesh, double zHeight)
        => ChainEdges(SliceSegmentsAt(mesh, zHeight).Select(s => (s.A, s.B)).ToList());

    private static List<(Point3D A, Point3D B, Point3D Tag)> SliceSegmentsAt(Mesh mesh, double zHeight)
    {
        var intersections = new List<(Point3D A, Point3D B, Point3D Tag)>();
        foreach (var tri in mesh.Triangles)
        {
            var seg = SliceTriangle(tri, zHeight);
            if (!seg.HasValue) continue;
            // 优先使用网格携带的法向 (STL 面法向 / 全局法向反向已写入),
            // 绕序叉积仅作退化兜底, 否则 FlipNormals 对 Slice 路径不生效。
            var normal = tri.Normal.Length >= 1e-9
                ? tri.Normal.Normalize()
                : Point3D.Cross(tri.V1 - tri.V0, tri.V2 - tri.V0).Normalize();
            if (normal.Length < 1e-9) continue;
            intersections.Add((seg.Value.A, seg.Value.B, normal));
        }
        return intersections;
    }

    /// <summary>
    /// 投影到 XY 平面: 把 3D 路径投影成 2D, Z 固定。
    /// 用于 "平面点胶" 模式 (忽略 Z 变化)。
    /// </summary>
    public List<List<Point3D>> ProjectToXY(List<List<Point3D>> paths, double fixedZ)
    {
        var result = new List<List<Point3D>>();
        foreach (var path in paths)
        {
            result.Add(path.Select(p => new Point3D(p.X, p.Y, fixedZ)).ToList());
        }
        return result;
    }

    // ---- 辅助: 串接边 (泛型 Tag 用于让曲面交点携带来源面法向) ----
    private static List<List<Point3D>> ChainEdges(List<(Point3D A, Point3D B)> edges)
        => ChainTaggedEdges(edges.Select(e => (e.A, e.B, 0)).ToList())
            .Select(chain => chain.Select(p => p.Point).ToList()).ToList();

    private static List<List<(Point3D Point, T Tag)>> ChainTaggedEdges<T>(
        List<(Point3D A, Point3D B, T Tag)> edges)
    {
        var remaining = new List<(Point3D A, Point3D B, T Tag)>(edges);
        var chains = new List<List<(Point3D Point, T Tag)>>();

        while (remaining.Count > 0)
        {
            var chain = new List<(Point3D Point, T Tag)>();
            var first = remaining[0];
            chain.Add((first.A, first.Tag));
            chain.Add((first.B, first.Tag));
            remaining.RemoveAt(0);

            // 向前延伸
            bool found = true;
            while (found)
            {
                found = false;
                var tail = chain[^1].Point;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var e = remaining[i];
                    if (Dist(e.A, tail) < 0.01) { chain.Add((e.B, e.Tag)); remaining.RemoveAt(i); found = true; break; }
                    if (Dist(e.B, tail) < 0.01) { chain.Add((e.A, e.Tag)); remaining.RemoveAt(i); found = true; break; }
                }
            }

            // 向后延伸
            found = true;
            while (found)
            {
                found = false;
                var head = chain[0].Point;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var e = remaining[i];
                    if (Dist(e.B, head) < 0.01) { chain.Insert(0, (e.A, e.Tag)); remaining.RemoveAt(i); found = true; break; }
                    if (Dist(e.A, head) < 0.01) { chain.Insert(0, (e.B, e.Tag)); remaining.RemoveAt(i); found = true; break; }
                }
            }

            chains.Add(chain);
        }
        return chains;
    }

    private static double Dist(Point3D a, Point3D b) => (a - b).Length;

    // ---- 辅助: 点简化 (Douglas-Peucker) ----
    private static List<Point3D> Simplify(List<Point3D> pts, double tol)
    {
        if (pts.Count <= 2) return pts;
        var result = new List<Point3D> { pts[0] };
        SimplizeRec(pts, 0, pts.Count - 1, tol, result);
        result.Add(pts[^1]);
        return result;
    }

    private static void SimplizeRec(List<Point3D> pts, int s, int e, double tol, List<Point3D> outList)
    {
        if (e - s < 2) return;
        double maxDist = 0;
        int maxIdx = 0;
        var a = pts[s];
        var b = pts[e];
        for (int i = s + 1; i < e; i++)
        {
            double d = PointLineDist(pts[i], a, b);
            if (d > maxDist) { maxDist = d; maxIdx = i; }
        }
        if (maxDist > tol)
        {
            SimplizeRec(pts, s, maxIdx, tol, outList);
            outList.Add(pts[maxIdx]);
            SimplizeRec(pts, maxIdx, e, tol, outList);
        }
    }

    private static double PointLineDist(Point3D p, Point3D a, Point3D b)
    {
        var ab = b - a;
        double abLen = ab.Length;
        if (abLen < 1e-9) return (p - a).Length;
        var ap = p - a;
        double t = Math.Clamp(Point3D.Dot(ap, ab) / (abLen * abLen), 0, 1);
        var proj = a + ab * t;
        return (p - proj).Length;
    }

    // ---- 辅助: 三角形切片 ----
    private static (Point3D A, Point3D B)? SliceTriangle(Triangle tri, double z)
    {
        var verts = new[] { tri.V0, tri.V1, tri.V2 };
        var crossings = new List<Point3D>();
        for (int i = 0; i < 3; i++)
        {
            var a = verts[i];
            var b = verts[(i + 1) % 3];
            if ((a.Z <= z && b.Z >= z) || (a.Z >= z && b.Z <= z))
            {
                double dz = b.Z - a.Z;
                if (Math.Abs(dz) < 1e-9) continue;
                double t = (z - a.Z) / dz;
                crossings.Add(new Point3D(
                    a.X + (b.X - a.X) * t,
                    a.Y + (b.Y - a.Y) * t,
                    z));
            }
        }
        if (crossings.Count < 2) return null;
        return (crossings[0], crossings[1]);
    }
}
