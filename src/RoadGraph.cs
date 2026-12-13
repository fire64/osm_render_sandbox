using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Дорожный граф города (Ф17.2 M1 v0.87, GDD §5.1/§11.2/§11.3). Строится из
/// ИСХОДНЫХ сегментов трафика (до мержа цепочек): узлы — перекрёстки
/// (квантование концов 1.5 м), звенья — направленные полосы, повороты —
/// соединения на перекрёстках. Всё детерминировано: выбор поворота — LCG
/// от сида машины, фазы светофоров — чистая функция времени и хэша узла
/// (GDD: «фазы — детерминированные функции времени», §11.3).
/// Упрощения v1 (журнал): любой linк может повернуть с любой полосы,
/// restriction по типу манёвра (no_left/no_right/no_straight/no_u_turn),
/// перекрёстки только на концах сегментов.
/// </summary>
public sealed class RoadGraph
{
    public enum TurnKind { None, NoLeft, NoRight, NoStraight, NoUTurn }

    public sealed class TurnRestriction
    {
        public long FromWay, ToWay;
        public TurnKind Kind;
    }

    public sealed class Junction
    {
        public int Id;
        public Vector3 Pos;
        public List<LaneLink> Incoming = new();
        public List<LaneLink> Outgoing = new();
        public bool Signalized;      // highway=traffic_signals рядом
        public bool HasStopSign;     // stop-знак рядом (нерегулируемый)
        public float PhaseOffset;    // смещение цикла от хэша узла
    }

    public sealed class LaneLink
    {
        public Vector3[] Points;     // ось сегмента (для backward — развёрнута)
        public float[] Cum;
        public float Total;
        public float LaneOff;        // офсет полосы (правосторонний, как SamplePath)
        public long WayId;
        public float MaxSpeed;       // м/с (OSM-класс дороги)
        public Junction From, To;
        public List<Turn> Turns = new();
        public bool ArrivalNS;       // группа фаз светофора по направлению въезда
        public bool Signalized => To?.Signalized == true;
        public bool StopSign => To != null && !To.Signalized && To.HasStopSign;
    }

    public sealed class Turn
    {
        public LaneLink Target;
        public float Weight;         // прямо 1.0 / направо 0.5 / налево 0.35
        public bool Forbidden;       // restriction-отношение OSM
    }

    public List<Junction> Junctions = new();
    public List<LaneLink> Links = new();
    public int ForbiddenTurns;

    private const float Snap = 1.5f;      // квантование концов (как MergeConnectedSegments)
    private const float SignalRadius = 12f;
    private const float MinJunctionWays = 2;

    /// <summary>Построить граф из исходных car-сегментов (до мержа).</summary>
    /// <param name="segs">Raw car-сегменты (WayId обязателен).</param>
    /// <param name="signalNodes">Позиции highway=traffic_signals.</param>
    /// <param name="stopSignNodes">Позиции highway=stop.</param>
    /// <param name="restrictions">Запреты манёвров из OSM.</param>
    public static RoadGraph Build(List<LivingCity.TrafficSegment> segs,
        List<Vector3> signalNodes, List<Vector3> stopSignNodes,
        List<TurnRestriction> restrictions)
    {
        var g = new RoadGraph();
        if (segs == null || segs.Count == 0) return g;

        // 1) Узлы: квантование концов сегментов; перекрёсток — ≥2 разных way
        //    или сигнал/знак в радиусе.
        var buckets = new Dictionary<(int, int), List<int>>();
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (s.Points is not { Length: >= 2 }) continue;
            AddEnd(buckets, s.Points[0], i);
            AddEnd(buckets, s.Points[^1], i);
        }
        var endsBySeg = new List<(Junction start, Junction end)>(segs.Count);
        var junctionsByCell = new Dictionary<(int, int), Junction>();
        var junctions = new List<(Vector3 pos, HashSet<long> ways, List<int> ends)>();
        foreach (var (cell, list) in buckets)
        {
            var ways = new HashSet<long>();
            foreach (int i in list)
                if (segs[i].WayId != 0) ways.Add(segs[i].WayId);
            if (ways.Count < MinJunctionWays && list.Count < 2) continue;
            // центр кластера — среднее концов
            Vector3 c = Vector3.Zero;
            foreach (int i in list) c += CellEnd(segs[i], cell);
            c /= list.Count;
            junctions.Add((c, ways, list));
        }
        // сегменты без перекрёстка на конце → фиктивные тупиковые узлы
        // (звено не даёт поворотов; машина там респавнится)
        var junctionOfEnd = new Dictionary<(int segIdx, bool isStart), Junction>();
        for (int j = 0; j < junctions.Count; j++)
        {
            var (pos, ways, ends) = junctions[j];
            var node = new Junction
            {
                Id = j,
                Pos = pos,
                PhaseOffset = (MathF.Abs(pos.X * 12.9898f + pos.Z * 78.233f) % 64f),
            };
            if (signalNodes != null)
                foreach (var sn in signalNodes)
                    if (sn.DistanceSquaredTo(pos) < SignalRadius * SignalRadius)
                    { node.Signalized = true; break; }
            if (!node.Signalized && stopSignNodes != null)
                foreach (var sn in stopSignNodes)
                    if (sn.DistanceSquaredTo(pos) < SignalRadius * SignalRadius)
                    { node.HasStopSign = true; break; }
            g.Junctions.Add(node);
            foreach (int i in ends)
            {
                var s = segs[i];
                bool isStart = s.Points[0].DistanceSquaredTo(pos) <=
                               s.Points[^1].DistanceSquaredTo(pos);
                junctionOfEnd[(i, isStart)] = node;
            }
        }

        // 2) Звенья: полоса = направление × lane-офсет (from/to уже в порядке движения)
        var restrictionKinds = new Dictionary<(long, long), List<TurnKind>>();
        if (restrictions != null)
            foreach (var r in restrictions)
            {
                var key = (r.FromWay, r.ToWay);
                if (!restrictionKinds.TryGetValue(key, out var list))
                    restrictionKinds[key] = list = new List<TurnKind>();
                list.Add(r.Kind);
            }

        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (s.Points is not { Length: >= 2 }) continue;
            junctionOfEnd.TryGetValue((i, true), out var js);
            junctionOfEnd.TryGetValue((i, false), out var je);

            // forward-полосы: points как есть, from=начало, to=конец
            var fwd = s.ForwardLanes is { Length: > 0 } ? s.ForwardLanes
                : new[] { s.LaneOffset };
            foreach (float off in fwd)
                g.Links.Add(MakeLink(s, js, je, off, forward: true));

            // backward-полосы: точки развёрнуты, from/to меняются местами
            if (!s.OneWay)
            {
                var bwd = s.BackwardLanes is { Length: > 0 } ? s.BackwardLanes
                    : new[] { s.LaneOffset };
                foreach (float off in bwd)
                    g.Links.Add(MakeLink(s, je, js, off, forward: false));
            }
        }

        // 3) Повороты на каждом узле (без разворота; restriction по типу,
        //    индекс restrictionKinds построен выше)
        foreach (var node in g.Junctions)
        {
            foreach (var inc in node.Incoming)
            {
                var arrDir = ArrivalDir(inc);
                foreach (var outg in node.Outgoing)
                {
                    if (outg == inc) continue;
                    var depDir = DepartureDir(outg);
                    // разворот: выезд почти противоположен въезду (~>150°)
                    float cross = arrDir.Z * depDir.X - arrDir.X * depDir.Z;
                    float dot = arrDir.X * depDir.X + arrDir.Z * depDir.Z;
                    float ang = MathF.Atan2(MathF.Abs(cross), MathF.Max(dot, -1f));
                    if (dot < 0f && ang > 2.62f) continue;

                    float w = MathF.Abs(cross) < 0.35f ? 1.0f
                        : cross < 0f ? 0.5f : 0.35f;
                    bool forbidden = false;
                    if (restrictionKinds.TryGetValue((inc.WayId, outg.WayId),
                            out var kinds))
                    {
                        foreach (var k in kinds)
                        {
                            if (k == TurnKind.NoUTurn && dot < 0f) forbidden = true;
                            else if (k == TurnKind.NoStraight &&
                                     MathF.Abs(cross) < 0.35f) forbidden = true;
                            else if (k == TurnKind.NoRight && cross < 0f) forbidden = true;
                            else if (k == TurnKind.NoLeft && cross > 0f) forbidden = true;
                        }
                        if (forbidden) g.ForbiddenTurns++;
                    }
                    inc.Turns.Add(new Turn { Target = outg, Weight = w, Forbidden = forbidden });
                }
            }
        }
        return g;
    }

    private static LaneLink MakeLink(LivingCity.TrafficSegment s, Junction from,
        Junction to, float laneOff, bool forward)
    {
        var pts = s.Points;
        int n = pts.Length;
        var p = new Vector3[n];
        if (forward)
        {
            Array.Copy(pts, p, n);
        }
        else
        {
            for (int i = 0; i < n; i++) p[i] = pts[n - 1 - i];
        }
        var link = new LaneLink
        {
            Points = p,
            LaneOff = laneOff,
            WayId = s.WayId,
            MaxSpeed = MathF.Max(s.SpeedMps, 5f),
            From = from,
            To = to,
        };
        link.Cum = new float[n];
        for (int i = 1; i < n; i++)
            link.Cum[i] = link.Cum[i - 1] + p[i - 1].DistanceTo(p[i]);
        link.Total = link.Cum[^1];
        link.ArrivalNS = GroupNS(DirAt(link,
            MathF.Max(0f, link.Total - 4f), link.Total));
        from?.Outgoing.Add(link);   // выезжает из From
        to?.Incoming.Add(link);     // приезжает в To
        return link;
    }

    private static void AddEnd(Dictionary<(int, int), List<int>> buckets,
        Vector3 p, int segIdx)
    {
        var key = CellKey(p);
        if (!buckets.TryGetValue(key, out var list))
            buckets[key] = list = new List<int>();
        list.Add(segIdx);
    }

    private static (int, int) CellKey(Vector3 p) =>
        ((int)MathF.Floor(p.X / Snap), (int)MathF.Floor(p.Z / Snap));

    private static Vector3 CellEnd(LivingCity.TrafficSegment s, (int, int) cell)
    {
        // ближайший к ячейке конец сегмента
        float d0 = DistToCell(s.Points[0], cell);
        float d1 = DistToCell(s.Points[^1], cell);
        return d0 <= d1 ? s.Points[0] : s.Points[^1];
    }

    private static float DistToCell(Vector3 p, (int, int) cell)
    {
        float cx = (cell.Item1 + 0.5f) * Snap, cz = (cell.Item2 + 0.5f) * Snap;
        float dx = p.X - cx, dz = p.Z - cz;
        return dx * dx + dz * dz;
    }

    private static Vector3 ArrivalDir(LaneLink link) =>
        DirAt(link, link.Total - 4f, link.Total);

    private static Vector3 DepartureDir(LaneLink link) =>
        DirAt(link, 0f, 4f);

    private static Vector3 DirAt(LaneLink link, float d0, float d1)
    {
        var a = SampleLane(link, MathF.Max(0f, d0), out _);
        var b = SampleLane(link, MathF.Min(link.Total, d1), out _);
        var d = b - a;
        d.Y = 0;
        return d.LengthSquared() > 1e-6f ? d.Normalized() : Vector3.Forward;
    }

    /// <summary>Позиция и курс на полосе (правосторонний офсет, как SamplePath).</summary>
    public static Vector3 SampleLane(LaneLink link, float dist, out Vector3 forward)
    {
        float d = Math.Clamp(dist, 0f, link.Total);
        int lo = 0, hi = link.Cum.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (link.Cum[mid] <= d) lo = mid;
            else hi = mid - 1;
        }
        float d0 = link.Cum[lo], d1 = link.Cum[lo + 1];
        float t = Math.Clamp((d - d0) / MathF.Max(d1 - d0, 1e-4f), 0f, 1f);
        Vector3 a = link.Points[lo], b = link.Points[lo + 1];
        var pos = a.Lerp(b, t);
        var dir = b - a;
        dir.Y = 0;
        forward = dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Forward;
        if (MathF.Abs(link.LaneOff) > 0.01f)
        {
            var right = new Vector3(-forward.Z, 0f, forward.X);
            if (right.LengthSquared() > 1e-6f)
                pos += right.Normalized() * link.LaneOff;
        }
        return pos;
    }

    // --- фазы светофоров (GDD §5.3: детерминированные, одна таблица для
    // авто и пешеходов; пешеходы подключаются в M2) ------------------------

    public const float Cycle = 64f;      // с (v1: единый цикл, упрощение)
    private const float Yellow = 3f;
    private const float AllRed = 2f;

    /// <summary>Зелёный для группы подходов узла? Чистая функция времени.</summary>
    public static bool IsGreen(Junction j, bool groupNS, float time)
    {
        float t = (time + j.PhaseOffset) % Cycle;
        float g1 = Cycle / 2f - AllRed;          // 30 с зелёного группе NS
        // NS: зелёный [0, g1), жёлтый [g1, g1+3), all-red [g1+3, g1+5)
        // EW: с g1+AllRed, симметрично
        if (groupNS) return t < g1;
        float t2 = t - (g1 + AllRed);
        return t2 >= 0f && t2 < g1;
    }

    /// <summary>Группа подхода: N–S (|dz|>|dx|) или E–W. По направлению въезда.</summary>
    public static bool GroupNS(Vector3 arrivalDir) =>
        MathF.Abs(arrivalDir.Z) >= MathF.Abs(arrivalDir.X);

    /// <summary>Ф17.30 (v0.115, §6.2 v4): блок-посты на ключевых узлах
    /// дорог — до k ближайших перекрёстков к точке (приоритет светофорным:
    /// вычет 25 м из дистанции), в кольце minD–maxD от игрока, с разносом
    /// между постами ≥ 40 м. Чистая функция — самотест.</summary>
    public static System.Collections.Generic.List<Junction>
        BlockPostJunctions(System.Collections.Generic.List<Junction> js,
            Godot.Vector2 pos, int k, float minD, float maxD)
    {
        var res = new System.Collections.Generic.List<Junction>();
        if (js == null || k <= 0) return res;
        var cand = new System.Collections.Generic
            .List<(Junction J, float Score)>();
        foreach (var j in js)
        {
            float d = new Godot.Vector2(j.Pos.X, j.Pos.Z).DistanceTo(pos);
            if (d >= minD && d <= maxD)
                cand.Add((j, d - (j.Signalized ? 25f : 0f)));
        }
        cand.Sort((a, b) => a.Score.CompareTo(b.Score));
        foreach (var (j, _) in cand)
        {
            if (res.Count >= k) break;
            bool far = true;
            foreach (var r in res)
                if (r.Pos.DistanceTo(j.Pos) < 40f) { far = false; break; }
            if (far) res.Add(j);
        }
        return res;
    }
}
