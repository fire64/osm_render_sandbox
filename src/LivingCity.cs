using GodotOsmRender;
using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

/// <summary>
/// Фаза 15.2 «Живой город»: трафик (автомобили, трамваи, речной транспорт)
/// через MultiMesh и анимация ориентиров (колесо обозрения, портовые краны,
/// маяки). Полностью работает на процедурных мешах и разделённых OBJ-группах,
/// а при наличии кастомных моделей в res://props/traffic/ автоматически
/// подхватывает их.
/// </summary>
public static partial class LivingCity
{
    /// <summary>Ф17.7 (v0.92): запрос на смену визуального пресета погоды
    /// от LivingCityNode → Main._Process (SetWeather): -1 — нет запроса,
    /// 0–3 — (int)GfxEnvironment.WeatherPreset.</summary>
    public static int WeatherRequest = -1;

    public enum TrafficKind
    {
        Car = 0,
        Tram = 1,
        RiverBoat = 2,
        Bus = 3,
        Trolleybus = 4,
    }

    // не readonly: WayId (Ф17.2) проставляется сразу после конструктора
    public struct TrafficSegment
    {
        public readonly TrafficKind Kind;
        public readonly Vector3[] Points;
        public readonly float SpeedMps;
        public readonly float LaneOffset;
        public readonly bool OneWay;
        public readonly float[] ForwardLanes;
        public readonly float[] BackwardLanes;
        public readonly string TurnLanes;
        public long WayId;   // Ф17.2 (v0.87): OSM way-источник (RoadGraph: restrictions)

        public TrafficSegment(TrafficKind kind, Vector3[] points,
            float speedMps, float laneOffset, bool oneWay,
            float[] forwardLanes = null, float[] backwardLanes = null,
            string turnLanes = null)
        {
            Kind = kind;
            Points = points;
            SpeedMps = speedMps;
            LaneOffset = laneOffset;
            OneWay = oneWay;
            ForwardLanes = forwardLanes;
            BackwardLanes = backwardLanes;
            TurnLanes = turnLanes;
        }
    }

    public sealed class TrafficPath
    {
        public TrafficKind Kind;
        public Vector3[] Points;
        public float[] CumDist;
        public float TotalLen;
        public float SpeedMps;
        public float LaneOffset;
        public bool OneWay;
        public float[] StopDists;
        public float[] ForwardLanes;
        public float[] BackwardLanes;
        public string TurnLanes;
        public float[] SignalDists;
    }

    private sealed class VehicleState
    {
        public TrafficPath Path;
        public float Dist;
        public float Dir; // +1f или -1f
        public float Speed;
        public Color Color;
        public float DwellTimer;
        public int NextStopIdx;
        public int LaneIdx;
        public float CurLaneOffset;
        public float TargetLaneOffset;
        public float CurSpeed;
        public int NextSignalIdx;
    }

        /// <summary>Управление через GOR_TRAFFIC=1|0 (по умолчанию включено).</summary>
        public static bool Enabled
        {
            get
            {
                string v = System.Environment.GetEnvironmentVariable("GOR_TRAFFIC");
                return string.IsNullOrEmpty(v) || (v != "0" &&
                    !v.Equals("false", StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>Ф17.2 (v0.87): TrafficSim v1 (машины по графу). Выключатель
        /// GOR_TRAFFIC_SIM=0 возвращает прежний цикл (автопрогоны/сравнение).</summary>
        public static bool SimEnabled
        {
            get
            {
                string v = System.Environment.GetEnvironmentVariable("GOR_TRAFFIC_SIM");
                return string.IsNullOrEmpty(v) || v != "0";
            }
        }

    private static int EnvInt(string name, int defVal)
    {
        string v = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int n) && n >= 0 ? n : defVal;
    }

    // --- классификаторы подвижных частей OBJ -----------------------------

    public static bool IsWheelRotatingPart(string objName)
    {
        if (string.IsNullOrEmpty(objName)) return false;
        return !(objName.StartsWith("aframe_", StringComparison.OrdinalIgnoreCase) ||
                 objName.StartsWith("pad_", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("main_axle", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("boarding_deck", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsCraneRotatingPart(string objName)
    {
        if (string.IsNullOrEmpty(objName)) return false;
        return !(objName.StartsWith("bogie_", StringComparison.OrdinalIgnoreCase) ||
                 objName.StartsWith("portal_", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("slewing_ring", StringComparison.OrdinalIgnoreCase));
    }

    // --- построение и слияние маршрутов трафика ---------------------------

    public static List<TrafficPath> BuildTrafficPaths(List<TrafficSegment> raw,
        List<Vector3> stopNodes = null)
    {
        var result = new List<TrafficPath>();
        if (raw == null || raw.Count == 0) return result;

        // Группируем по виду транспорта, чтобы не склеивать автодороги с реками.
        foreach (TrafficKind kind in Enum.GetValues<TrafficKind>())
        {
            var pool = new List<TrafficSegment>();
            foreach (var s in raw)
            {
                if (s.Kind == kind && s.Points is { Length: >= 2 })
                    pool.Add(s);
            }
            if (pool.Count == 0) continue;

            var chains = MergeConnectedSegments(pool);
            float minLen = kind == TrafficKind.RiverBoat ? 40f : 25f;
            foreach (var ch in chains)
            {
                var path = CreatePath(kind, ch.Points, ch.SpeedMps,
                    ch.LaneOffset, ch.OneWay, ch.ForwardLanes, ch.BackwardLanes, ch.TurnLanes);
                if (path != null && path.TotalLen >= minLen)
                {
                    if (kind == TrafficKind.Car && stopNodes is { Count: > 0 })
                        path.SignalDists = ProjectSignals(path, stopNodes);
                    if (kind == TrafficKind.RiverBoat)
                    {
                        // Ф17.22: пристани по расписанию §5.6 — равномерно
                        // вдоль линии; катер v1 идёт одной стороной (круг
                        // по встречной — v2)
                        path.OneWay = true;
                        path.StopDists = RiverTransitSim.PlaceBerths(
                            path.TotalLen, RiverTransitSim.BerthCount(path.TotalLen));
                    }
                    result.Add(path);
                }
            }
        }
        return result;
    }

    private static float[] ProjectSignals(TrafficPath path, List<Vector3> stopNodes)
    {
        var dists = new List<float>();
        var pts = path.Points;
        var cum = path.CumDist;
        foreach (var sn in stopNodes)
        {
            float bestSq = 14f * 14f;
            float bestD = -1f;
            for (int i = 1; i < pts.Length; i++)
            {
                float dx = pts[i].X - pts[i - 1].X, dz = pts[i].Z - pts[i - 1].Z;
                float lenSq = dx * dx + dz * dz;
                float t = lenSq > 1e-4f
                    ? Math.Clamp(((sn.X - pts[i - 1].X) * dx + (sn.Z - pts[i - 1].Z) * dz) / lenSq, 0f, 1f)
                    : 0f;
                float px = pts[i - 1].X + dx * t, pz = pts[i - 1].Z + dz * t;
                float ex = sn.X - px, ez = sn.Z - pz;
                float dSq = ex * ex + ez * ez;
                if (dSq < bestSq) { bestSq = dSq; bestD = cum[i - 1] + (cum[i] - cum[i - 1]) * t; }
            }
            if (bestD >= 8f && bestD <= path.TotalLen - 4f)
                dists.Add(bestD);
        }
        if (dists.Count == 0) return null;
        dists.Sort();
        var dedup = new List<float>();
        foreach (float d in dists)
            if (dedup.Count == 0 || d - dedup[^1] >= 25f)
                dedup.Add(d);
        return dedup.ToArray();
    }

    private static List<TrafficSegment> MergeConnectedSegments(
        List<TrafficSegment> pool)
    {
        // Пространственный индекс концов (квантование 1.5 м) для O(N) слияния.
        const float snapSq = 2.25f; // 1.5 м
        var used = new bool[pool.Count];
        var startBuckets = new Dictionary<(int, int), List<int>>();
        var endBuckets = new Dictionary<(int, int), List<int>>();

        static (int, int) Cell(Vector3 p) =>
            ((int)MathF.Floor(p.X / 2f), (int)MathF.Floor(p.Z / 2f));

        for (int i = 0; i < pool.Count; i++)
        {
            var pts = pool[i].Points;
            var cs = Cell(pts[0]);
            if (!startBuckets.TryGetValue(cs, out var ls))
                startBuckets[cs] = ls = new List<int>();
            ls.Add(i);

            var ce = Cell(pts[^1]);
            if (!endBuckets.TryGetValue(ce, out var le))
                endBuckets[ce] = le = new List<int>();
            le.Add(i);
        }

        var outList = new List<TrafficSegment>(pool.Count);
        for (int i = 0; i < pool.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;

            var s0 = pool[i];
            var pts = new List<Vector3>(s0.Points);
            bool oneWay = s0.OneWay;
            float speed = s0.SpeedMps;
            float lane = s0.LaneOffset;

            // Продление вперёд от конца цепочки.
            for (int hop = 0; hop < 32; hop++)
            {
                Vector3 tail = pts[^1];
                int nextIdx = FindMatch(tail, oneWay, true, pool, used,
                    startBuckets, endBuckets, snapSq, out bool reverse);
                if (nextIdx < 0) break;
                used[nextIdx] = true;
                var np = pool[nextIdx].Points;
                if (!reverse)
                {
                    for (int k = 1; k < np.Length; k++) pts.Add(np[k]);
                }
                else
                {
                    for (int k = np.Length - 2; k >= 0; k--) pts.Add(np[k]);
                }
                if (pool[nextIdx].OneWay) oneWay = true;
            }

            // Продление назад от начала цепочки.
            for (int hop = 0; hop < 32; hop++)
            {
                Vector3 head = pts[0];
                int prevIdx = FindMatch(head, oneWay, false, pool, used,
                    startBuckets, endBuckets, snapSq, out bool reverse);
                if (prevIdx < 0) break;
                used[prevIdx] = true;
                var pp = pool[prevIdx].Points;
                var prefix = new List<Vector3>(pp.Length);
                if (!reverse)
                {
                    for (int k = 0; k < pp.Length - 1; k++) prefix.Add(pp[k]);
                }
                else
                {
                    for (int k = pp.Length - 1; k >= 1; k--) prefix.Add(pp[k]);
                }
                prefix.AddRange(pts);
                pts = prefix;
                if (pool[prevIdx].OneWay) oneWay = true;
            }

            outList.Add(new TrafficSegment(s0.Kind, pts.ToArray(),
                speed, lane, oneWay, s0.ForwardLanes, s0.BackwardLanes, s0.TurnLanes));
        }
        return outList;
    }

    private static int FindMatch(Vector3 anchor, bool chainOneWay,
        bool forwardExt, List<TrafficSegment> pool, bool[] used,
        Dictionary<(int, int), List<int>> startBuckets,
        Dictionary<(int, int), List<int>> endBuckets,
        float snapSq, out bool reverse)
    {
        reverse = false;
        int cx = (int)MathF.Floor(anchor.X / 2f);
        int cz = (int)MathF.Floor(anchor.Z / 2f);
        float bestSq = snapSq;
        int bestIdx = -1;
        bool bestRev = false;

        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                var cell = (cx + dx, cz + dz);
                if (forwardExt)
                {
                    // Хвост -> начало другого (прямо) или конец двустороннего (разворот).
                    if (startBuckets.TryGetValue(cell, out var ls))
                    {
                        foreach (int j in ls)
                        {
                            if (used[j]) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[0]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = false; }
                        }
                    }
                    if (!chainOneWay && endBuckets.TryGetValue(cell, out var le))
                    {
                        foreach (int j in le)
                        {
                            if (used[j] || pool[j].OneWay) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[^1]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = true; }
                        }
                    }
                }
                else
                {
                    // Голова <- конец другого (прямо) или начало двустороннего (разворот).
                    if (endBuckets.TryGetValue(cell, out var le))
                    {
                        foreach (int j in le)
                        {
                            if (used[j]) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[^1]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = false; }
                        }
                    }
                    if (!chainOneWay && startBuckets.TryGetValue(cell, out var ls))
                    {
                        foreach (int j in ls)
                        {
                            if (used[j] || pool[j].OneWay) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[0]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = true; }
                        }
                    }
                }
            }
        reverse = bestRev;
        return bestIdx;
    }

        private static float DistXZSq(Vector3 a, Vector3 b)
        {
            float dx = a.X - b.X, dz = a.Z - b.Z;
            return dx * dx + dz * dz;
        }

        /// <summary>Ф17.22: суммарное число пристаней на речных линиях
        /// (для метрик/selftest; пути с StopDists = пристани).</summary>
        public static int CountRiverBerths(List<TrafficPath> paths)
        {
            int total = 0;
            if (paths == null) return 0;
            foreach (var p in paths)
                if (p is { Kind: TrafficKind.RiverBoat, StopDists: not null })
                    total += p.StopDists.Length;
            return total;
        }

    private static TrafficPath CreatePath(TrafficKind kind, Vector3[] points,
        float speedMps, float laneOffset, bool oneWay,
        float[] forwardLanes = null, float[] backwardLanes = null,
        string turnLanes = null)
    {
        if (points == null || points.Length < 2) return null;
        var cum = new float[points.Length];
        float total = 0f;
        for (int i = 1; i < points.Length; i++)
        {
            total += points[i - 1].DistanceTo(points[i]);
            cum[i] = total;
        }
        if (total < 1f) return null;
        return new TrafficPath
        {
            Kind = kind,
            Points = points,
            CumDist = cum,
            TotalLen = total,
            SpeedMps = speedMps,
            LaneOffset = laneOffset,
            OneWay = oneWay,
            ForwardLanes = forwardLanes,
            BackwardLanes = backwardLanes,
            TurnLanes = turnLanes,
        };
    }

    /// <summary>Сэмплирует позицию и единичный вектор направления вдоль маршрута.</summary>
    /// <summary>Ф17.9: тестовый хелпер ленты (та же логика FIFO, что в Node).</summary>
    public static void TickerAddForTest(List<(string Text, double At)> list, string text, double at)
    {
        list.Add(($"{(int)(at % 24.0):00}:{(int)((at % 24.0) % 1.0 * 60.0):00} · {text}", at));
        while (list.Count > 6) list.RemoveAt(0);
    }

    public static Vector3 SamplePath(TrafficPath path, float dist,
        bool reverseDir, out Vector3 forward, float? laneOffsetOverride = null)
    {
        float d = dist % path.TotalLen;
        if (d < 0f) d += path.TotalLen;

        int lo = 0, hi = path.CumDist.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (path.CumDist[mid] <= d) lo = mid;
            else hi = mid - 1;
        }

        float d0 = path.CumDist[lo];
        float d1 = path.CumDist[lo + 1];
        float segLen = MathF.Max(d1 - d0, 1e-4f);
        float t = Math.Clamp((d - d0) / segLen, 0f, 1f);

        Vector3 a = path.Points[lo];
        Vector3 b = path.Points[lo + 1];
        Vector3 pos = a.Lerp(b, t);
        Vector3 dir = b - a;
        if (reverseDir) dir = -dir;
        forward = dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Forward;

        // Правостороннее смещение по полосе в горизонтальной плоскости.
        float laneOff = laneOffsetOverride ?? path.LaneOffset;
        if (MathF.Abs(laneOff) > 0.01f)
        {
            Vector3 right = new Vector3(-forward.Z, 0f, forward.X);
            if (right.LengthSquared() > 1e-6f)
                pos += right.Normalized() * laneOff;
        }
        return pos;
    }

    /// <summary>Базис транспорта: локальная ось -Z направлена по движению, Y вверх.</summary>
    public static Basis BuildVehicleBasis(Vector3 forward)
    {
        Vector3 fwd = forward.LengthSquared() > 1e-6f
            ? forward.Normalized() : Vector3.Forward;
        Vector3 zAxis = -fwd;
        Vector3 xAxis = Vector3.Up.Cross(zAxis);
        if (xAxis.LengthSquared() < 1e-6f) xAxis = Vector3.Right;
        else xAxis = xAxis.Normalized();
        Vector3 yAxis = zAxis.Cross(xAxis).Normalized();
        return new Basis(xAxis, yAxis, zAxis);
    }

    // --- процедурные стилизованные меши транспорта -----------------------

    private static ArrayMesh _carMeshDay, _carMeshNight;
    private static ArrayMesh _tramMeshDay, _tramMeshNight;
    private static ArrayMesh _boatMeshDay, _boatMeshNight;
    private static ArrayMesh _busMeshDay, _busMeshNight;
    private static ArrayMesh _trolleyMeshDay, _trolleyMeshNight;

    public static ArrayMesh GetVehicleMesh(TrafficKind kind, bool night)
    {
        string objName = kind switch
        {
            TrafficKind.Car => "traffic/car",
            TrafficKind.Tram => "traffic/tram",
            TrafficKind.Bus => "traffic/bus",
            TrafficKind.Trolleybus => "traffic/trolleybus",
            _ => "traffic/riverboat",
        };
        if (ObjLoader.Exists(objName) && ObjLoader.Get(objName) != null)
            return OsmMeshBuilder.GetOrBuildObjArrayMesh(objName);

        return kind switch
        {
            TrafficKind.Car => night
                ? (_carMeshNight ??= BuildCarMesh(true))
                : (_carMeshDay ??= BuildCarMesh(false)),
            TrafficKind.Tram => night
                ? (_tramMeshNight ??= BuildTramMesh(true))
                : (_tramMeshDay ??= BuildTramMesh(false)),
            TrafficKind.Bus => night
                ? (_busMeshNight ??= BuildBusMesh(true, false))
                : (_busMeshDay ??= BuildBusMesh(false, false)),
            TrafficKind.Trolleybus => night
                ? (_trolleyMeshNight ??= BuildBusMesh(true, true))
                : (_trolleyMeshDay ??= BuildBusMesh(false, true)),
            _ => night
                ? (_boatMeshNight ??= BuildRiverBoatMesh(true))
                : (_boatMeshDay ??= BuildRiverBoatMesh(false)),
        };
    }

    private static ArrayMesh BuildCarMesh(bool night)
    {
        // Длина 4.2 м (-Z вперёд), ширина 1.76 м, высота 1.48 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White; // тинтится per-instance цветом кузова
        Box(body, 0f, 0f, 0.22f, 0.78f, 0.86f, 2.05f, w);         // кузов
        Box(body, 0f, 0.25f, 0.78f, 1.38f, 0.72f, 1.02f, w);       // крыша/стойки
        var tire = new Color(0.10f, 0.10f, 0.12f);
        foreach (float sx in new[] { -0.82f, 0.82f })
            foreach (float sz in new[] { -1.32f, 1.32f })
                Box(body, sx, sz, 0.0f, 0.36f, 0.12f, 0.34f, tire);
        var glass = night ? new Color(0.12f, 0.15f, 0.22f) : new Color(0.18f, 0.24f, 0.32f);
        Box(body, 0f, 0.25f, 0.84f, 1.28f, 0.74f, 0.84f, glass);   // остекление
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.42f,
            Metallic = 0.25f,
        });
        ArrayMesh mesh = body.Commit();

        // Светотехника отдельным сурфейсом (эмиссия в сумерки/ночь).
        var lights = new SurfaceTool();
        lights.Begin(Mesh.PrimitiveType.Triangles);
        Color headCol = new Color(1.0f, 0.96f, 0.82f);
        Color tailCol = new Color(0.95f, 0.15f, 0.12f);
        Box(lights, -0.58f, -2.06f, 0.44f, 0.60f, 0.16f, 0.03f, headCol);
        Box(lights, 0.58f, -2.06f, 0.44f, 0.60f, 0.16f, 0.03f, headCol);
        Box(lights, -0.58f, 2.06f, 0.46f, 0.60f, 0.16f, 0.03f, tailCol);
        Box(lights, 0.58f, 2.06f, 0.46f, 0.60f, 0.16f, 0.03f, tailCol);
        lights.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.88f, 0.70f),
            EmissionEnergyMultiplier = night ? 2.6f : 0f,
            Roughness = 0.2f,
        });
        AddSurfaceTo(mesh, lights);
        return mesh;
    }

    private static ArrayMesh BuildTramMesh(bool night)
    {
        // Трамвай ~13.2 м длиной, 2.4 м шириной, пантограф до 5.45 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White;
        Color skirt = new Color(0.18f, 0.19f, 0.22f);
        Color roof = new Color(0.78f, 0.78f, 0.80f);
        Box(body, 0f, 0f, 0.28f, 0.95f, 1.18f, 6.5f, w);           // нижний пояс
        Box(body, 0f, 0f, 0.06f, 0.28f, 0.98f, 6.1f, skirt);       // тележки
        Box(body, 0f, 0f, 2.55f, 3.05f, 1.14f, 6.4f, w);           // верхний пояс
        Box(body, 0f, 0f, 3.05f, 3.22f, 0.96f, 6.0f, roof);        // крыша
        // Пантограф до контактного провода (~5.45 м)
        Box(body, 0f, -1.6f, 3.22f, 5.45f, 0.06f, 0.06f, skirt);
        Box(body, 0f, -1.6f, 5.38f, 5.46f, 0.72f, 0.08f, skirt);
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.45f,
            Metallic = 0.15f,
        });
        ArrayMesh mesh = body.Commit();

        // Панорамные окна + фары (ночью тёплый свет салона).
        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.82f, 0.48f) : new Color(0.16f, 0.24f, 0.34f);
        Box(win, 0f, 0f, 0.95f, 2.55f, 1.19f, 6.2f, winCol);
        Box(win, 0f, -6.52f, 0.50f, 0.75f, 0.42f, 0.04f, new Color(1f, 0.95f, 0.8f));
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.80f, 0.45f),
            EmissionEnergyMultiplier = night ? 1.8f : 0f,
            Roughness = 0.2f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static ArrayMesh BuildBusMesh(bool night, bool trolleybus)
    {
        // Автобус/троллейбус ~11.2 м длиной, 2.5 м шириной; штанги до 5.55 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White;
        Color skirt = new Color(0.16f, 0.17f, 0.20f);
        Color roof = new Color(0.84f, 0.85f, 0.86f);
        Box(body, 0f, 0f, 0.34f, 1.05f, 1.22f, 5.5f, w);
        Box(body, 0f, 0f, 2.55f, 3.00f, 1.18f, 5.4f, w);
        Box(body, 0f, 0f, 3.00f, 3.12f, 1.04f, 5.1f, roof);
        foreach (float sx in new[] { -1.10f, 1.10f })
            foreach (float sz in new[] { -3.4f, 3.2f })
                Box(body, sx, sz, 0f, 0.48f, 0.15f, 0.46f, skirt);
        if (trolleybus)
        {
            // Две токоприёмные штанги к контактной сети 5.6 м
            Box(body, -0.35f, 1.5f, 3.12f, 5.55f, 0.04f, 0.04f, skirt);
            Box(body, 0.35f, 1.5f, 3.12f, 5.55f, 0.04f, 0.04f, skirt);
        }
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.44f,
            Metallic = 0.15f,
        });
        ArrayMesh mesh = body.Commit();

        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.86f, 0.56f) : new Color(0.16f, 0.24f, 0.34f);
        Box(win, 0f, 0f, 1.05f, 2.55f, 1.23f, 5.25f, winCol);
        Box(win, -0.82f, -5.52f, 0.52f, 0.72f, 0.20f, 0.04f, new Color(1f, 0.96f, 0.82f));
        Box(win, 0.82f, -5.52f, 0.52f, 0.72f, 0.20f, 0.04f, new Color(1f, 0.96f, 0.82f));
        Box(win, 0f, -5.52f, 2.65f, 2.90f, 0.75f, 0.04f, new Color(1.0f, 0.65f, 0.15f)); // табло маршрута
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.82f, 0.48f),
            EmissionEnergyMultiplier = night ? 1.8f : 0f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static ArrayMesh BuildRiverBoatMesh(bool night)
    {
        // Речной теплоход/катер ~14 м длиной, 3.5 м шириной.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color hull = Colors.White; // тинтится на белый/тёмно-синий
        Color deck = new Color(0.76f, 0.72f, 0.64f);
        Color navy = new Color(0.16f, 0.24f, 0.38f);
        Box(body, 0f, 0.5f, 0.0f, 0.95f, 1.65f, 5.4f, hull);       // корпус
        Box(body, 0f, -5.6f, 0.1f, 0.95f, 1.05f, 1.2f, hull);      // носовая часть
        Box(body, 0f, 0.2f, 0.95f, 1.08f, 1.58f, 5.2f, deck);      // палуба
        Box(body, 0f, 0.8f, 1.08f, 2.35f, 1.28f, 3.6f, hull);      // салон
        Box(body, 0f, -1.6f, 2.35f, 2.95f, 0.92f, 1.1f, navy);     // рубка
        Box(body, 0f, 0.8f, 2.35f, 3.75f, 0.05f, 0.05f, navy);     // мачта
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.5f,
        });
        ArrayMesh mesh = body.Commit();

        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.85f, 0.52f) : new Color(0.18f, 0.28f, 0.38f);
        Box(win, 0f, 0.8f, 1.35f, 2.10f, 1.30f, 3.3f, winCol);
        Box(win, 0f, 0.8f, 3.70f, 3.92f, 0.14f, 0.14f, Colors.White);
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.82f, 0.48f),
            EmissionEnergyMultiplier = night ? 2.0f : 0f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static void AddSurfaceTo(ArrayMesh dst, SurfaceTool st)
    {
        var tmp = st.Commit();
        if (tmp != null && tmp.GetSurfaceCount() > 0)
        {
            dst.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles,
                tmp.SurfaceGetArrays(0));
            dst.SurfaceSetMaterial(dst.GetSurfaceCount() - 1,
                tmp.SurfaceGetMaterial(0));
        }
    }

    private static void Box(SurfaceTool st, float cx, float cz, float y0,
        float y1, float hx, float hz, Color col)
    {
        float x0 = cx - hx, x1 = cx + hx, z0 = cz - hz, z1 = cz + hz;
        void Tri(Vector3 a, Vector3 b, Vector3 c)
        {
            var n = (b - a).Cross(c - a);
            n = n.LengthSquared() > 1e-10f ? n.Normalized() : Vector3.Up;
            st.SetNormal(n); st.SetColor(col); st.AddVertex(a);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(b);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(c);
        }
        Vector3 P(float x, float y, float z) => new(x, y, z);
        Tri(P(x0, y1, z0), P(x0, y1, z1), P(x1, y1, z1));
        Tri(P(x0, y1, z0), P(x1, y1, z1), P(x1, y1, z0));
        Tri(P(x0, y0, z0), P(x1, y0, z1), P(x0, y0, z1));
        Tri(P(x0, y0, z0), P(x1, y0, z0), P(x1, y0, z1));
        Tri(P(x0, y0, z1), P(x1, y0, z1), P(x1, y1, z1));
        Tri(P(x0, y0, z1), P(x1, y1, z1), P(x0, y1, z1));
        Tri(P(x1, y0, z0), P(x0, y0, z0), P(x0, y1, z0));
        Tri(P(x1, y0, z0), P(x0, y1, z0), P(x1, y1, z0));
        Tri(P(x1, y0, z1), P(x1, y0, z0), P(x1, y1, z0));
        Tri(P(x1, y0, z1), P(x1, y1, z0), P(x1, y1, z1));
        Tri(P(x0, y0, z0), P(x0, y0, z1), P(x0, y1, z1));
        Tri(P(x0, y0, z0), P(x0, y1, z1), P(x0, y1, z0));
    }

    // --- рантайм-узел живого города ---------------------------------------

    private static readonly Color[] CarPalette =
    {
        new(0.82f, 0.83f, 0.85f), // серебристый
        new(0.22f, 0.24f, 0.28f), // графитовый
        new(0.92f, 0.92f, 0.90f), // белый
        new(0.16f, 0.24f, 0.40f), // тёмно-синий
        new(0.58f, 0.16f, 0.16f), // бордовый
        new(0.86f, 0.68f, 0.16f), // жёлтый (такси)
        new(0.20f, 0.34f, 0.26f), // тёмно-зелёный
        new(0.46f, 0.42f, 0.36f), // бежево-серый
    };

    private static readonly Color[] TramPalette =
    {
        new(0.74f, 0.16f, 0.16f), // классический красный
        new(0.16f, 0.38f, 0.66f), // синий (Москва)
        new(0.86f, 0.64f, 0.14f), // жёлто-оранжевый
    };

    private static readonly Color[] BoatPalette =
    {
        new(0.92f, 0.93f, 0.95f),
        new(0.20f, 0.32f, 0.48f),
        new(0.75f, 0.24f, 0.20f),
    };

    public static LivingCityNode Mount(OsmMeshBuilder.Result res, Node parent,
        bool night, double cityHours = 12.0)
    {
        if (res == null || parent == null) return null;

        bool hasTraffic = Enabled && ((res.TrafficPaths is { Count: > 0 }) ||
                          (res.Transit?.Routes is { Count: > 0 }));
        bool hasProps = Enabled && ((res.AnimatedWheels?.Count ?? 0) +
                        (res.AnimatedCranes?.Count ?? 0) +
                        (res.BeaconTops?.Count ?? 0) > 0);
        bool hasPeds = PedsEnabled && ((res.PedPaths is { Count: > 0 }) ||
                       (res.PedHangouts is { Count: > 0 }));
        if (!hasTraffic && !hasProps && !hasPeds) return null;

        var node = new LivingCityNode { Name = "living_city", CityHours = cityHours };
        node.Initialize(res, night);
        parent.AddChild(node);

        GD.Print($"[living] авто:{node.CarCount} автоб:{node.BusCount} тролл:{node.TrolleyCount} " +
                 $"трамв:{node.TramCount} реч:{node.BoatCount} пеш:{node.PedCount} | колеса:{node.WheelCount} " +
                 $"краны:{node.CraneCount} маяки:{node.BeaconCount}");
        return node;
    }

    // --- TrafficSim v1 (Ф17.2 M1 v0.87): машины по звеньям RoadGraph -------

    /// <summary>Состояние машины в симуляции v1 (детерминированное, без Godot).</summary>
    public sealed class CarSimState
    {
        public RoadGraph.LaneLink Link;
        public float Dist;              // вдоль линка, м
        public float Speed;             // м/с
        public float Desired;           // желаемая скорость
        public float Driver = 1f;       // характер: 0.85–1.15 (GDD §5.2)
        public uint Rng;                // LCG для выбора поворота (детерминизм)
        public float WaitTimer;         // стоянка на stop-знаке
        public float StuckTime;         // метрика взаимной блокировки
        public RoadGraph.Junction Traversing;  // пересекает узел (null — на линке)
        public RoadGraph.LaneLink Target;      // линк после узла
        public Vector3 TravFrom, TravCtrl, TravTo;
        public float TravT, TravLen;
        public Vector3 Pos, Fwd = Vector3.Forward;
        public bool InJunction => Traversing != null;
    }

    /// <summary>Красный/зелёный учтён? Группа подхода — свойство линка.</summary>
    private static bool CanPass(RoadGraph.LaneLink link, float time) =>
        !link.Signalized || RoadGraph.IsGreen(link.To, link.ArrivalNS, time);

    /// <summary>Кто-то пересекает узел прямо сейчас? (въезд сериализуется —
    /// траектории поворотов v1 могут пересекаться у центра.)</summary>
    private static bool JunctionBusy(RoadGraph.Junction node, List<CarSimState> all)
    {
        if (node == null) return false; // конец линка вне перекрёстка — «свободен»
        foreach (var o in all)
            if (o.Traversing == node) return true;
        return false;
    }

    /// <summary>Взвешенный выбор поворота (LCG, детерминирован).</summary>
    // Ф17.15: счётчик объездов заторов (CI-метрика [traffic-metrics])
    public static int DetoursTotal;

    /// <summary>Выбор поворота по весам (детерминированный LCG). Ф17.15:
    /// объезд затора — джем-линки выкидываются из жребия, если есть чистая
    /// альтернатива; все джемные — едем как ехали (детерминизм сохранён).</summary>
    public static RoadGraph.Turn PickTurn(CarSimState st, RoadGraph.LaneLink link)
    {
        float totalAll = 0f, totalClean = 0f;
        int jammed = 0;
        foreach (var t in link.Turns)
        {
            if (t.Forbidden) continue;
            totalAll += t.Weight;
            if (TrafficJamSim.SlowFactorForLink(t.Target) < 1f) jammed++;
            else totalClean += t.Weight;
        }
        bool detour = jammed > 0 && totalClean > 0f;
        float total = detour ? totalClean : totalAll;
        if (total <= 0f) return null;
        st.Rng = st.Rng * 1664525u + 1013904223u;
        float r = (st.Rng >> 8) / 16777216f * total;
        foreach (var t in link.Turns)
        {
            if (t.Forbidden) continue;
            if (detour && TrafficJamSim.SlowFactorForLink(t.Target) < 1f) continue;
            r -= t.Weight;
            if (r <= 0f)
            {
                if (detour) DetoursTotal++;
                return t;
            }
        }
        return null;
    }

    private static Vector3 Bezier(Vector3 a, Vector3 c, Vector3 b, float t)
    {
        float u = 1f - t;
        return a * (u * u) + c * (2f * u * t) + b * (t * t);
    }

    /// <summary>Контрольная точка дуги поворота: пересечение линий двух полос
    /// (естественный срез угла в своём квадранте — не задевает полосы
    /// встречных подходов). Прямые/параллельные — середина хорды.</summary>
    private static Vector3 TurnCtrl(Vector3 p1, Vector3 d1, Vector3 p2, Vector3 d2,
        Vector3 fallback)
    {
        // d1 — куда въехали, d2 — куда выедем; ищем p1 + t·d1 = p2 − s·d2
        float den = d1.X * (-d2.Z) - d1.Z * (-d2.X);
        if (MathF.Abs(den) < 1e-3f)
            return (p1 + p2) / 2f; // прямая или разворот
        float t = ((p2.X - p1.X) * (-d2.Z) - (p2.Z - p1.Z) * (-d2.X)) / den;
        t = Math.Clamp(t, 0.2f, (p1.DistanceTo(p2) * 1.5f));
        var c = p1 + d1 * t;
        if (float.IsNaN(c.X) || float.IsNaN(c.Z)) return fallback;
        return c;
    }

    /// <summary>
    /// Шаг машины по графу (чистая функция — самотест зовёт напрямую):
    /// IDM-lite следование, стоп на красный/жёлтый-близко, стоянка+уступание
    /// на stop-знаке, проезд узла по дуге Безье, выбор поворота по весам.
    /// </summary>
    public static void StepCarSim(float dt, CarSimState st, List<CarSimState> all,
        RoadGraph graph, float time)
    {
        if (st.Link == null) return;

        // 1) Пересечение узла по дуге — не останавливаемся внутри (нет deadlock)
        if (st.InJunction)
        {
            float dur = MathF.Max(st.TravLen / MathF.Max(st.Speed, 2.5f), 0.25f);
            st.TravT = MathF.Min(st.TravT + dt, dur);
            float t = st.TravT / dur;
            st.Pos = Bezier(st.TravFrom, st.TravCtrl, st.TravTo, t);
            var ahead = Bezier(st.TravFrom, st.TravCtrl, st.TravTo,
                MathF.Min(t + 0.06f, 1f)) - st.Pos;
            ahead.Y = 0;
            if (ahead.LengthSquared() > 1e-6f) st.Fwd = ahead.Normalized();
            st.Speed = MathF.Max(st.Speed, 2.5f);
            if (t >= 1f)
            {
                st.Link = st.Target;
                st.Dist = 1.0f;
                st.Traversing = null;
                st.Target = null;
            }
            return;
        }

        // 2) Желаемая скорость: класс дороги × характер, лидер на линке
        // Ф17.15: затор линка (GOR_JAM_TEST/ДТП) — ×0.5, сим-машины
        // честно вязнут, объезды PickTurn на перекрёстке
        st.Desired = st.Link.MaxSpeed * st.Driver
            * TrafficJamSim.SlowFactorForLink(st.Link);
        float bestGap = float.MaxValue, bestSpeed = 0f, leaderDist = float.MaxValue;
        foreach (var o in all)
        {
            if (o == st || o.InJunction || o.Link != st.Link) continue;
            float gap = o.Dist - st.Dist;
            // порог 0.01: при подползании к стоп-линии лидер не должен
            // «пропасть» из поля зрения — зажим 2 м обязан работать всегда
            if (gap > 0.01f && gap < bestGap)
            {
                bestGap = gap;
                bestSpeed = o.Speed;
                leaderDist = o.Dist;
            }
        }
        if (bestGap < 15f)
            st.Desired = MathF.Min(st.Desired,
                bestGap < 3f ? 0f
                    : MathF.Max(0f, bestSpeed + (bestGap - 3f) * 1.4f));

        // 3) Конец линка: светофор / stop-знак / занятый узел на зелёном
        float distEnd = st.Link.Total - st.Dist;
        bool green = CanPass(st.Link, time);
        bool busy = st.Link.To != null && JunctionBusy(st.Link.To, all);
        if (st.Link.Signalized && !green)
        {
            if (distEnd < 20f)
                st.Desired = MathF.Min(st.Desired,
                    MathF.Max(0f, (distEnd - 4.5f) * 0.85f));
            if (distEnd <= 4.5f) st.Desired = 0f;
        }
        else if (busy)
        {
            // узел занят (въезд сериализован): стоп на линии 4.5 м — за
            // поперечными полосами; committed-машина гасит ход в «горле»,
            // не откатываясь назад и не углубляясь в зону пересечений
            if (distEnd < 8f)
                st.Desired = MathF.Min(st.Desired,
                    MathF.Max(0f, (distEnd - 4.7f) * 1.5f));
        }
        if (st.Link.StopSign && distEnd < 9f)
        {
            // Нерегулируемый: уступаю тому, кто ближе к своей линии (строгий
            // порядок «кто ближе — тот первый», при равенстве — меньший Rng).
            // Такой порядок тотален → очереди рассасываются, deadlock нет.
            bool yield = false;
            foreach (var o in all)
            {
                if (o == st) continue;
                if (o.Traversing == st.Link.To) { yield = true; break; }
                if (o.Link?.To == st.Link.To && !o.InJunction)
                {
                    float od = o.Link.Total - o.Dist;
                    if (od < distEnd - 0.5f) { yield = true; break; }
                    if (MathF.Abs(od - distEnd) <= 0.5f && o.Rng < st.Rng)
                    { yield = true; break; }
                }
            }
            if (yield)
                st.Desired = MathF.Min(st.Desired,
                    distEnd > 4.7f
                        ? MathF.Max(0f, (distEnd - 4.7f) * 1.2f)
                        : 0f);
        }

        // 4) Разгон/торможение (тормоз резче газа: 12 м/с² против 4.5)
        if (st.Desired < st.Speed)
            st.Speed = MathF.Max(st.Desired, st.Speed - 12f * dt);
        else
            st.Speed = MathF.Min(st.Desired, st.Speed + 4.5f * dt);

        // 5) Продвижение. Линия Total-4.5 — точка решения: кто пересёк её на
        //    зелёном при свободном узле — «committed», едёт дугу без отката;
        //    остальные не пересекают её на красный/занятый узел. Плюс зажим
        //    2 м до лидера (дискретный шаг длинный).
        float line = st.Link.Total - 4.5f;
        bool committed = st.Dist > line;
        st.Dist += st.Speed * dt;
        if (st.Link.Signalized && (!green || busy) && !committed)
            st.Dist = MathF.Min(st.Dist, line);
        if (leaderDist < float.MaxValue && st.Dist > leaderDist - 2f)
            st.Dist = leaderDist - 2f;

        // 6) Въезд в узел: дуга стартует прямо с линии решения
        if (st.Dist >= line && CanPass(st.Link, time) &&
            !JunctionBusy(st.Link.To, all))
        {
            var turn = PickTurn(st, st.Link);
            if (turn == null)
            {
                var oldLink = st.Link;
                Respawn(st, graph, all);
                if (st.Link == oldLink)
                {
                    // тупик, свободного места нет: стоим у края, не «едем в стену»
                    st.Speed = 0f;
                    st.Dist = st.Link.Total;
                    st.Pos = RoadGraph.SampleLane(st.Link, st.Link.Total, out st.Fwd);
                }
                return;
            }
            st.Traversing = st.Link.To;
            st.Target = turn.Target;
            st.TravFrom = RoadGraph.SampleLane(st.Link, st.Dist, out var inDir);
            st.TravTo = RoadGraph.SampleLane(turn.Target, 1.2f, out var outDir);
            st.TravCtrl = TurnCtrl(st.TravFrom, inDir, st.TravTo, outDir,
                st.Traversing.Pos);
            st.TravLen = MathF.Max(st.TravFrom.DistanceTo(st.TravTo), 2f);
            st.TravT = 0f;
            st.Speed = MathF.Max(st.Speed, 2.5f);
            return;
        }

        // 7) Метрика взаимной блокировки: стоит не по правилам и не в тупике
        //    (линк без манёвров — «припарковался у края», это не блокировка)
        bool heldByRule = (st.Link.Signalized && !CanPass(st.Link, time)) ||
                          (st.Link.Signalized && CanPass(st.Link, time) &&
                           busy && distEnd < 4.7f) ||
                          (st.Link.StopSign && distEnd < 4.7f);
        if (st.Speed < 0.3f && !heldByRule && st.Link.Turns.Count > 0)
            st.StuckTime += dt;
        else st.StuckTime = 0f;

        // 8) Позиция на полосе
        st.Pos = RoadGraph.SampleLane(st.Link, st.Dist, out st.Fwd);
    }

    /// <summary>Переспавн на случайном линке (детерминированный LCG).</summary>
    public static void Respawn(CarSimState st, RoadGraph graph, List<CarSimState> all)
    {
        if (graph?.Links is not { Count: > 0 }) return;
        for (int attempt = 0; attempt < 24; attempt++)
        {
            st.Rng = st.Rng * 1664525u + 1013904223u;
            var link = graph.Links[(int)((st.Rng >> 8) % (uint)graph.Links.Count)];
            st.Rng = st.Rng * 1664525u + 1013904223u;
            float dist = (st.Rng >> 8) / 16777216f * MathF.Max(link.Total - 8f, 0f);
            bool free = true;
            foreach (var o in all)
                if (o != st && o.Link == link && MathF.Abs(o.Dist - dist) < 8f)
                { free = false; break; }
            if (!free) continue;
            st.Link = link;
            st.Dist = dist;
            st.Speed = 0f;
            st.WaitTimer = 0f;
            st.StuckTime = 0f;
            st.Traversing = null;
            st.Pos = RoadGraph.SampleLane(link, dist, out st.Fwd);
            return;
        }
        // не нашли свободного места — оставляем как есть (следующий шаг решит)
    }

    public sealed partial class LivingCityNode : Node3D
    {
        private readonly List<(MultiMesh Mm, List<VehicleState> States)> _groups = new();
        private Dictionary<TrafficPath, int> _pathIdx;   // Ф17.14: заторы по сегментам
        private int _studentsCount;                      // Ф17.15: школьники
        private bool _jamTestPending;                    // Ф17.14: GOR_JAM_TEST
        private readonly List<Node3D> _wheels = new();
        private readonly List<(Node3D Pivot, float Phase)> _cranes = new();
        private readonly List<(OmniLight3D Light, MeshInstance3D Bulb, float Phase, bool Night)> _beacons = new();
        private float _time;
        // Ф17.2: TrafficSim v1 — граф + сим-машины поверх групп MultiMesh
        public RoadGraph Graph;
        private List<CarSimState> _simCars;
        private readonly Dictionary<VehicleState, CarSimState> _simByState = new();
        private float _metricTimer;
        // масштаб времени симуляции (CI-прогон «10 игровых минут пика»:
        // GOR_TRAFFIC_SCALE=5 → 650 сим-секунд за 130 реальных)
        private readonly float _simScale =
            MathF.Max(1f, (float)EnvD2("GOR_TRAFFIC_SCALE", 1.0));
        private float _simTime;

        private static double EnvD2(string name, double def) =>
            double.TryParse(System.Environment.GetEnvironmentVariable(name),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v)
                ? v : def;

        public int CarCount { get; private set; }
        public int BusCount { get; private set; }
        public int TrolleyCount { get; private set; }
        public int TramCount { get; private set; }
        public int BoatCount { get; private set; }
        public int RiverBerthTotal => _riverBerthsTotal;   // Ф17.22: пристани
        private int _riverBerthsTotal;
        public int WheelCount => _wheels.Count;
        public int CraneCount => _cranes.Count;
        public int BeaconCount => _beacons.Count;

        public void Initialize(OsmMeshBuilder.Result res, bool night)
        {
            var cars = SpawnVehicles(res.TrafficPaths, TrafficKind.Car,
                (int)MathF.Round(EnvInt("GOR_TRAFFIC_CARS", 220) *
                    EconomySim.TrafficDemand(CityHours % 24.0)), CarPalette, night, "traffic_cars",
                CityHours % 24.0);
            CarCount = cars;

            // Ф17.2 (v0.87): TrafficSim v1 — машины едут по звеньям графа
            // и поворачивают на перекрёстках (GOR_TRAFFIC_SIM=0 — старый цикл).
            if (SimEnabled && res.TrafficSegmentsRaw is { Count: > 0 })
                InitSimCars(res, cars);

            // Ф17.8 (v0.93): реестр интераблов §7.1 — из рендер-тегов + остановки ОТ
            _interactables.Clear();
            foreach (var it in OsmMeshBuilder.Interactables) _interactables.Add(it);
            // Ф17.23: гидранты города (§6.6) — бонус струи пожарного ×1.5
            _fireHydrants.Clear();
            if (res.FireHydrants != null) _fireHydrants.AddRange(res.FireHydrants);
            var ptPaths = new List<TrafficPath>();
            if (PublicTransit.Enabled && res.Transit?.Routes is { Count: > 0 })
            {
                foreach (var r in res.Transit.Routes)
                {
                    var tp = new TrafficPath
                    {
                        Kind = r.Kind switch
                        {
                            PublicTransit.TransitKind.Bus => TrafficKind.Bus,
                            PublicTransit.TransitKind.Trolleybus => TrafficKind.Trolleybus,
                            _ => TrafficKind.Tram,
                        },
                        Points = r.Points,
                        CumDist = r.CumDist,
                        TotalLen = r.TotalLen,
                        SpeedMps = r.SpeedMps,
                        LaneOffset = r.LaneOffset,
                        OneWay = true,
                        StopDists = r.StopDists,
                    };
                    ptPaths.Add(tp);
                    // Ф17.8: остановки как интераблы §7.2 (SamplePath по StopDists)
                    if (r.StopDists is { Length: > 0 })
                        foreach (float sd in r.StopDists)
                            _interactables.Add(("stop", "Остановка ОТ",
                                SamplePath(tp, sd, false, out _)));
                }
            }

            var busPalette = new Color[]
            {
                new(0.14f, 0.44f, 0.78f),
                new(0.88f, 0.88f, 0.90f),
                new(0.18f, 0.56f, 0.34f),
            };
            // Ф17.9 (v0.94): пулы × спрос §9.1 (от времени старта города)
            double tod0 = CityHours % 24.0;
            BusCount = SpawnVehicles(ptPaths, TrafficKind.Bus,
                (int)MathF.Round(EnvInt("GOR_PT_BUSES", 48) * EconomySim.BusPoolFactor(tod0)),
                busPalette, night, "pt_buses");
            TrolleyCount = SpawnVehicles(ptPaths, TrafficKind.Trolleybus,
                (int)MathF.Round(EnvInt("GOR_PT_TROLLEYS", 24) * EconomySim.BusPoolFactor(tod0)),
                busPalette, night, "pt_trolleys");

            var tramSource = ptPaths.Exists(p => p.Kind == TrafficKind.Tram) ? ptPaths : res.TrafficPaths;
            var trams = SpawnVehicles(tramSource, TrafficKind.Tram,
                EnvInt("GOR_TRAFFIC_TRAMS", 32), TramPalette, night, "traffic_trams");
            TramCount = trams;

            var boats = SpawnVehicles(res.TrafficPaths, TrafficKind.RiverBoat,
                EnvInt("GOR_TRAFFIC_BOATS", 16), BoatPalette, night, "traffic_boats",
                tod0);
            BoatCount = boats;
            _riverBerthsTotal = CountRiverBerths(res.TrafficPaths);

            // Ф17.4 (v0.89): жёлтые NPC-такси — видимый поток (GDD §5.7, плейсхолдер)
            var taxiPalette = new Color[]
            {
                new(0.92f, 0.78f, 0.12f), new(0.85f, 0.72f, 0.10f),
            };
            SpawnVehicles(res.TrafficPaths, TrafficKind.Car,
                (int)MathF.Round(EnvInt("GOR_TAXI_COUNT", 20) *
                    EconomySim.TaxiDemand(CityHours % 24.0)), taxiPalette, night, "taxi_cars",
                CityHours % 24.0);

            // Ф17.5 (v0.90): EMS — полиция/скорая/пожарная с мигалками
            InitEms(res.TrafficPaths, night);

            // Вращающиеся колёса обозрения (ступенчатый пивот на оси Y=18.35).
            if (res.AnimatedWheels is { Count: > 0 })
            {
                ArrayMesh wheelMesh = OsmMeshBuilder.GetOrBuildObjArrayMesh(
                    "park/big_wheel#rot");
                if (wheelMesh != null)
                {
                    foreach (Transform3D baseXf in res.AnimatedWheels)
                    {
                        var holder = new Node3D { Transform = baseXf };
                        var pivot = new Node3D { Position = new Vector3(0f, 18.35f, 0f) };
                        var mi = new MeshInstance3D
                        {
                            Mesh = wheelMesh,
                            Position = new Vector3(0f, -18.35f, 0f),
                            VisibilityRangeEnd = 1600f,
                        };
                        pivot.AddChild(mi);
                        holder.AddChild(pivot);
                        AddChild(holder);
                        _wheels.Add(pivot);
                    }
                }
            }

            // Поворачивающиеся стрелы портовых кранов (вокруг Y).
            if (res.AnimatedCranes is { Count: > 0 })
            {
                ArrayMesh craneMesh = OsmMeshBuilder.GetOrBuildObjArrayMesh(
                    "port/crane#rot");
                if (craneMesh != null)
                {
                    int idx = 0;
                    foreach (Transform3D baseXf in res.AnimatedCranes)
                    {
                        var holder = new Node3D { Transform = baseXf };
                        var pivot = new Node3D();
                        pivot.AddChild(new MeshInstance3D
                        {
                            Mesh = craneMesh,
                            VisibilityRangeEnd = 1400f,
                        });
                        holder.AddChild(pivot);
                        AddChild(holder);
                        _cranes.Add((pivot, idx++ * 1.37f));
                    }
                }
            }

            // Мигающие маяки.
            if (res.BeaconTops is { Count: > 0 })
            {
                var bulbMesh = new SphereMesh { Radius = 0.48f, Height = 0.96f };
                int idx = 0;
                foreach (Vector3 top in res.BeaconTops)
                {
                    var mat = new StandardMaterial3D
                    {
                        AlbedoColor = new Color(1.0f, 0.92f, 0.65f),
                        EmissionEnabled = true,
                        Emission = new Color(1.0f, 0.85f, 0.40f),
                        EmissionEnergyMultiplier = night ? 5.0f : 1.5f,
                    };
                    var bulb = new MeshInstance3D
                    {
                        Mesh = bulbMesh,
                        MaterialOverride = mat,
                        Position = top,
                    };
                    AddChild(bulb);
                    var light = new OmniLight3D
                    {
                        Position = top,
                        OmniRange = night ? 45f : 12f,
                        LightEnergy = night ? 6.0f : 0.8f,
                        LightColor = new Color(1.0f, 0.86f, 0.45f),
                        ShadowEnabled = false,
                    };
                    AddChild(light);
                    _beacons.Add((light, bulb, idx++ * 1.9f, night));
                }
            }

            InitPedestrians(res);
            InitResidents(res);
            Step(0f);
        }

        // --- Ф17.3 (v0.88): жители (HouseholdGen + PedSim) ---------------------

        /// <summary>Часы города (0–24, идёт с неба/GOR_DAYTIME) — задаёт Main.</summary>
        public double CityHours { get; set; } = 12.0;

        private PedGraph PedNet;
        private List<Resident> _residents;
        private readonly List<(MultiMesh Mm, List<Resident> List)> _resGroups = new();
        private double _hoursAbs;              // монотонные часы города
        private double _lastCityHours = double.NaN;
        private float _resMetricTimer;
        private float _resTrackTimer;
        private int _households, _apartments, _populationEstimate;

        /// <summary>Ф17.4: автобусная линия — бус + остановки маршрута
        /// (узлы пешеходного графа, позиции, дистанции на маршруте).</summary>
        private sealed class BusLine
        {
            public VehicleState Bus;
            public float[] StopDists;
            public int[] StopNodes;
            public Vector3[] StopPos;   // Ф17.34: позиции остановок (адресный выход)
        }

        private readonly List<BusLine> _busLines = new();
        private readonly Dictionary<VehicleState, BusLine> _busLineOf = new();
        private TransitSim.StopGraph _stopGraph;   // Ф17.32: соседи остановок

        private static readonly Vector3[] SeatOffsets =
        {
            new(0.8f, 1.1f, 0.4f), new(-0.8f, 1.1f, 0.4f),
            new(0.8f, 1.1f, -0.6f), new(-0.8f, 1.1f, -0.6f),
            new(0.8f, 1.1f, -1.6f), new(-0.8f, 1.1f, -1.6f),
        };

        // Ф17.5 (v0.90): EMS — юниты, события, мигалки (GDD §5.8 + §6.6)
        private sealed class EmsVisual
        {
            public EmsSim.Unit Unit;
            public VehicleState Veh;
            public MeshInstance3D Beacon;
            public Color BeaconColor;
        }

        private readonly List<EmsSim.Unit> _emsUnits = new();
        private readonly List<EmsSim.Incident> _emsIncidents = new();
        private readonly List<EmsVisual> _emsVisuals = new();
        private List<LivingCity.TrafficPath> _carPaths;
        private double _emsNextEvent = 5.0;  // первое событие через 5 игровых мин
        private uint _emsRng = 20261210u;
        private int _emsIncidentId;
        private int _panicCallsSeen;         // Ф17.33: обработанные вызовы свидетелей
        private bool _emsWitnessFight;       // Ф17.33: следующее событие — Fight (звонок)
        private float _emsMetricTimer;

        // Ф17.6 (v0.91): экономика — бюджет города, аренда, суточный roll-up
        private int _econLastDay = -1;
        private int _econLastWeek = -1;
        private float _econPrevFare;         // выручка ОТ на прошлый roll-up
        private float _econPrevFines;        // штрафы полиции на прошлый roll-up
        private float _econMetricTimer;

        // Ф17.7 (v0.92): погода — фронты по сиду, эффекты GDD §9.2
        private readonly uint _weatherSeed = unchecked((uint)EnvInt("GOR_WEATHER_SEED", 20261211));
        private int _weatherLastKind = -1;
        private int _weatherFrontChanges;
        private float _weatherMetricTimer;
        private WeatherSim.WKind _weatherCur = WeatherSim.WKind.Clear;
        // Ф17.8 (v0.93): интерактив §7 — реестр объектов, меню, HUD
        private readonly List<(string Kind, string Label, Vector3 Pos)> _interactables = new();
        private CanvasLayer _interactLayer;
        private Label _interactLabel;
        private int _interactTarget = -1;
        private string _interactMenu = "";     // ""|shop|atm|stop
        private string _menuLabel = "";
        private string _menuText = "";
        private string _hintText = "";
        private string _toastText = "";
        private float _toastTimer;
        private bool _ePrev, _escPrev;
        private readonly bool[] _numPrev = new bool[7];
        private bool _autoBuyDone;
        private float _interactMetricTimer;
        private string _forceMenuKind = (System.Environment.GetEnvironmentVariable("GOR_MENU_OPEN") ?? "").Trim().ToLowerInvariant();
        /// <summary>Мост из Main: позиция игрока (GOR_PLAYER=1).</summary>
        public Vector3 PlayerPos;
        /// <summary>Мост из Main: игрок существует.</summary>
        public bool PlayerPresent;
        /// <summary>Мост из Main: игрок сидит в автобусе (Ф17.4).</summary>
        public bool PlayerInBus;
        // Ф17.9 (v0.94): лента города (M6) — FIFO событий
        private readonly List<(string Text, double At)> _ticker = new();
        private string _tickerWindow = "";
        private WeatherSim.WKind _tickerWeatherPrev = WeatherSim.WKind.Clear;
        private Label _tickerLabel;
        private CanvasLayer _tickerLayer;
        // Ф17.11 (v0.96): сейв ведёт Step (Main._Process голодает на сборке);
        // позицию камеры даёт Main через хук
        private float _saveTimer;
        private bool _savedOnce;
        private bool _wantedNewsPosted;   // Ф17.12: новость 6★ однажды за эпизод
        public static Func<(float X, float Z, float Yaw)> SavePosProvider;

        /// <summary>Ф17.11: погода города из сейва (визуал и §9.2-эффекты).</summary>
        public void ApplyLoadedWeather(WeatherSim.WKind w)
        {
            _weatherCur = w;
            _tickerWeatherPrev = w;
        }

        /// <summary>Ф17.11 (v0.96, M6): GOR_SAVE=1 — запись сейва через
        /// GOR_SAVE_AT_SEC сек (по умолчанию 45) из Step города.</summary>
        private void StepSave(float dt)
        {
            if (_savedOnce ||
                System.Environment.GetEnvironmentVariable("GOR_SAVE") != "1") return;
            _saveTimer += dt;
            float at96 = 45f;
            if (float.TryParse(System.Environment.GetEnvironmentVariable("GOR_SAVE_AT_SEC"),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out float a96) && a96 > 1f)
                at96 = a96;
            if (_saveTimer < at96) return;
            _savedOnce = true;
            string w96 = _weatherCur switch
            {
                WeatherSim.WKind.Overcast => "overcast",
                WeatherSim.WKind.Rain => "rain",
                WeatherSim.WKind.Fog => "fog",
                _ => "clear",
            };
            var (px96, pz96, yaw96) = SavePosProvider?.Invoke() ?? (0f, 0f, 0f);
            var sd96 = new SaveDataV1(SaveGame.Version, _hoursAbs % 24.0, w96,
                EmsSim.WantedLevel, EconomySim.PlayerWallet, EconomySim.PlayerBank,
                px96, pz96, yaw96, TickerDump());
            string sp96 = SaveGame.ResolvePath();
            if (SaveGame.Write(sp96, sd96, out string err96))
                GD.Print($"[save-metrics] записано: " +
                         $"{System.IO.Path.GetFullPath(sp96)}: часы {_hoursAbs % 24.0:F2}, " +
                         $"погода {w96}, розыск {EmsSim.WantedLevel}, кошелёк " +
                         $"{EconomySim.PlayerWallet:0} ₡, банк {EconomySim.PlayerBank:0} ₡, " +
                         $"тикер {sd96.Ticker.Length}");
            else
                GD.Print($"[save-metrics] ошибка записи {sp96}: {err96}");
        }
        private float _tickerMetricTimer;

        /// <summary>Добавить событие в ленту города (FIFO, ≤6 записей).</summary>
        private void TickerPush(string text)
        {
            _ticker.Add(($"{(int)(_hoursAbs % 24.0):00}:{(int)((_hoursAbs % 24.0) % 1.0 * 60.0):00} · {text}", _hoursAbs));
            while (_ticker.Count > 6) _ticker.RemoveAt(0);
        }

        public int ResidentCount => _residents?.Count ?? 0;

        private void InitResidents(OsmMeshBuilder.Result res)
        {
            int budget = EnvInt("GOR_CITY_PED_B", 80);
            if (budget <= 0 || res.PedPaths is not { Count: > 0 }) return;

            PedNet = PedGraph.Build(res.PedPaths, res.PedCrossingNodes,
                res.TrafficSignalNodes);
            if (PedNet.Nodes.Count == 0) return;

            var busStops = new List<Vector3>();
            var schoolPois = new List<Vector3>();   // Ф17.15: школы для маршрутов
            if (res.PedHangouts != null)
                foreach (var ho in res.PedHangouts)
                    if (ho.Kind == PedHangoutKind.BusStop)
                        busStops.Add(ho.Pos);
            if (res.PedHangouts != null)
                foreach (var ho in res.PedHangouts)
                    if (ho.Kind == PedHangoutKind.School)
                        schoolPois.Add(ho.Pos);

            uint seed = 20261209u;
            int repres = EnvInt("GOR_CITY_REPR", 12);
            _hoursAbs = CityHours;
            _residents = HouseholdGen.Generate(res.ResidentialSites, PedNet,
                busStops, schoolPois, seed, budget, _hoursAbs,
                (float)(_hoursAbs % 24.0),
                repres, out _households, out _apartments, out _populationEstimate);
            foreach (var r15 in _residents)
                if (r15.IsStudent) _studentsCount++;
            // Ф17.4: масштаб скорости жителей (GOR_CITY_PED_SPEED, деф. 1) —
            // для CI-прогонов с cap-delta Godot (llvmpipe) аналог GOR_TRAFFIC_SCALE
            float pedSpeedScale = (float)EnvD2("GOR_CITY_PED_SPEED", 1.0);
            if (pedSpeedScale > 0.01f && MathF.Abs(pedSpeedScale - 1f) > 0.01f)
                foreach (var r in _residents)
                    r.Speed = MathF.Min(r.Speed * pedSpeedScale, 40f);
            if (_residents.Count == 0) return;

            // 4 варианта мешей пешеходов (как у ходячих) — группы жителей
            for (int v = 0; v < 4; v++)
            {
                var list = new List<Resident>();
                for (int i = 0; i < _residents.Count; i++)
                    if ((i & 3) == v)
                    {
                        _residents[i].VisVariant = v;
                        _residents[i].VisIdx = list.Count;
                        list.Add(_residents[i]);
                    }
                if (list.Count == 0) continue;
                var mesh = GetPedestrianMesh(v);
                if (mesh == null) continue;
                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    UseColors = true,
                    Mesh = mesh,
                    InstanceCount = list.Count,
                };
                for (int i = 0; i < list.Count; i++)
                {
                    uint hc = (uint)((i * 2246822519u) + (uint)v * 59u + 7u);
                    mm.SetInstanceColor(i, PedJacketPalette[hc % (uint)PedJacketPalette.Length]);
                    // старт: спят дома (скрыты) — позиция дома
                    mm.SetInstanceTransform(i, new Transform3D(
                        new Basis(new Vector3(0.001f, 0, 0), new Vector3(0, 0.001f, 0),
                            new Vector3(0, 0, 0.001f)),
                        PedNet.Nodes[list[i].HomeNode] + Vector3.Up * 1.2f));
                }
                AddChild(new MultiMeshInstance3D
                {
                    Name = $"residents_{v}",
                    Multimesh = mm,
                    VisibilityRangeEnd = 420f,
                });
                _resGroups.Add((mm, list));
            }

            int crossings = 0;
            foreach (bool c in PedNet.IsCrossing) if (c) crossings++;

            // Ф17.4: связка «автобус ↔ остановки маршрута ↔ граф тротуаров»
            _busLines.Clear();
            _busLineOf.Clear();
            foreach (var (mm, states) in _groups)
                foreach (var st in states)
                {
                    if (st.Path.Kind is not (TrafficKind.Bus or TrafficKind.Trolleybus) ||
                        st.Path.StopDists is not { Length: >= 2 }) continue;
                    var nodes = new List<int>();
                    foreach (float sd in st.Path.StopDists)
                    {
                        var sp = SamplePath(st.Path, sd, false, out _);
                        int n = PedNet.NearestNode(sp);
                        if (n >= 0 && PedNet.Nodes[n].DistanceTo(sp) < 15f)
                            nodes.Add(n);
                    }
                    if (nodes.Count < 2) continue;
                    var stopPos34 = new Vector3[nodes.Count];
                    for (int i34 = 0; i34 < nodes.Count; i34++)
                        stopPos34[i34] = PedNet.Nodes[nodes[i34]];
                    var line = new BusLine
                    {
                        Bus = st,
                        StopDists = st.Path.StopDists,
                        StopNodes = nodes.ToArray(),
                        StopPos = stopPos34,
                    };
                    _busLines.Add(line);
                    _busLineOf[st] = line;
                    // Ф17.32: реестр остановок с соседями — пересборка
                    // (линий мало, остановок немного — дёшево)
                    var linesArr = new int[_busLines.Count][];
                    for (int li = 0; li < _busLines.Count; li++)
                        linesArr[li] = _busLines[li].StopNodes;
                    _stopGraph = TransitSim.BuildStopGraph(linesArr);
                    TickerPush($"ОТ: остановок {_stopGraph.Nodes.Count}, " +
                               $"перегонов {_stopGraph.Edges.Count}, " +
                               $"хабов {_stopGraph.HubCount}");
                    GD.Print($"[transit-stops] остановок {_stopGraph.Nodes.Count} " +
                             $"(хабов {_stopGraph.HubCount}), " +
                             $"перегонов {_stopGraph.Edges.Count}");
                }

            GD.Print($"[city-residents] v1: зданий {res.ResidentialSites?.Count ?? 0}, " +
                     $"домохозяйств {_households}, квартир {_apartments}, " +
                     $"жителей {_residents.Count} (население ~{_populationEstimate / 1000} тыс), " +
                     $"узлов графа {PedNet.Nodes.Count}, переходов {crossings}, " +
                     $"остановок {busStops.Count}, линий ОТ {_busLines.Count}, " +
                     $"старт CityHours={CityHours:F2} " +
                     $"(GOR_DAYTIME={System.Environment.GetEnvironmentVariable("GOR_DAYTIME") ?? "—"})");
        }

        /// <summary>Переход закрыт для жителя? (светофор — общая фаза с авто;
        /// нерегулируемый — машины симуляции рядом.) При редких кадрах (dt ≥ 2.5 с,
        /// CI/llvmpipe ~3 с/кадр) пешеход «пережидает» переход внутри кадра —
        /// иначе простаивание на переходах съедает весь путь (кинематика LOD-B).</summary>
        private bool PedMustWait(int node, float dt)
        {
            if (dt >= 2.5f) return false;
            if (PedNet == null || !PedNet.IsCrossing[node]) return false;
        var p = PedNet.Nodes[node];
        if (PedNet.Signalized[node] && Graph != null)
        {
            // ближайший сигнальный перекрёсток RoadGraph — общая фаза
            RoadGraph.Junction best = null;
            float bestSq = 40f * 40f;
            foreach (var cand in Graph.Junctions)
            {
                if (!cand.Signalized) continue;
                float sq = cand.Pos.DistanceSquaredTo(p);
                if (sq < bestSq) { bestSq = sq; best = cand; }
            }
            if (best != null)
            {
                // идти можно, когда дороге у перехода КРАСНЫЙ
                bool wait = RoadGraph.IsGreen(best, RoadGroupAt(p), _simTime);
                if (wait) PedSim.CrossingWaits++;
                return wait;
            }
            return false;
        }
        if (_simCars != null)
            foreach (var c in _simCars)
                if (!c.InJunction && c.Pos.DistanceSquaredTo(p) < 64f)
                {
                    PedSim.CrossingWaits++;
                    return true;
                }
        return false;
    }

        /// <summary>Группа дороги у точки перехода (N–S / E–W) — по ближайшему
        /// сегменту полосного звена RoadGraph.</summary>
        private bool RoadGroupAt(Vector3 p)
        {
            if (Graph == null) return false;
            float bestSq = float.MaxValue;
            bool ns = false;
            foreach (var l in Graph.Links)
            {
                var pts = l.Points;
                for (int i = 0; i + 1 < pts.Length; i++)
                {
                    float sq = pts[i].DistanceSquaredTo(p);
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        var d = pts[i + 1] - pts[i];
                        ns = MathF.Abs(d.Z) >= MathF.Abs(d.X);
                    }
                }
            }
            return ns;
        }

        private void StepResidents(float dt)
        {
            if (_residents == null || _residents.Count == 0) return;

            // дельта игровых часов: при авто-времени — от неба; при статичном
            // небе — виртуальный ход 1 реальная секунда = 1 игровая минута (GDD §11.3),
            // чтобы жители жили и на эталонных прогонах с фиксированным светом
            double dtH = 0.0;
            if (!double.IsNaN(_lastCityHours))
            {
                dtH = CityHours - _lastCityHours;
                if (dtH < -1.0) dtH += 24.0;
                if (dtH < 0.0 || dtH > 6.0) dtH = 0.0; // скачок пресета — без шага
            }
            if (dtH <= 0.0) dtH = dt / 60.0;
            _lastCityHours = CityHours;
            _hoursAbs += dtH;

            // Ф17.22: метрики речного ОТ (GOR_RIVER_METRICS=1, раз в 10 с)
            _riverMetricTimer += dt;
            if (_riverMetricTimer >= 10f)
            {
                _riverMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_RIVER_METRICS") == "1")
                    GD.Print($"[river-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"катеров {BoatCount}, пристаней {_riverBerthsTotal}, " +
                             $"dwell {RiverTransitSim.DwellS:0} с, интервал " +
                             $"{RiverTransitSim.IntervalMin(_hoursAbs):0} мин, " +
                             $"ходят: {(RiverTransitSim.ShouldRun(_hoursAbs) ?
                                 "да" : "нет — ночной простой §13.1")}");
            }

            foreach (var r in _residents)
                PedSim.StepResident(dt, dtH, r, PedNet, _hoursAbs,
                    node => PedMustWait(node, dt));

            // Ф17.4: пассажиры ОТ — посадка/высадка у остановившихся автобусов
            foreach (var r in _residents)
            {
                if (r.Phase == ResPhase.AtStop && _busLines.Count > 0)
                {
                    foreach (var line in _busLines)
                    {
                        var b = line.Bus;
                        if (b.DwellTimer <= 0f) continue;
                        var busPos = SamplePath(b.Path, b.Dist, b.Dir < 0f, out _);
                        float sq = busPos.DistanceSquaredTo(r.Pos);
                        int onBoard = 0;
                        foreach (var o in _residents)
                            if (o.Phase == ResPhase.OnBus && o.BusRef == b) onBoard++;
                        if (!TransitSim.TryBoard(r, true, sq, onBoard)) continue;
                        r.Phase = ResPhase.OnBus;
                        r.BusRef = b;
                        r.BoardedIdx = NearestStopIdx(line, b.Dist);
                        r.SeatOffset = SeatOffsets[(r.VisIdx + r.VisVariant) % SeatOffsets.Length];
                        bool paid = TransitSim.PayFare(r);
                        TransitSim.BoardedTotal++;
                        r.Track += paid ? "bus(₡)@" : "bus(заяц)@";
                        if (!paid) EmsSim.RegisterFareEvader(); // заяц → розыск (M4)
                        break;
                    }
                }
                else if (r.Phase == ResPhase.OnBus && r.BusRef is VehicleState bus)
                {
                    // Ф17.34: Fwd = тангенс пути автобуса — питает сидячую
                    // позу в рендере (стоячая база от последнего шага ушла)
                    var busPos34 = SamplePath(bus.Path, bus.Dist, bus.Dir < 0f,
                        out Vector3 busFwd34);
                    r.Pos = busPos34 + r.SeatOffset;
                    r.Fwd = busFwd34;
                    if (bus.DwellTimer > 0f &&
                        _busLineOf.TryGetValue(bus, out var curLine))
                    {
                        int curIdx = NearestStopIdx(curLine, bus.Dist);
                        int goal = r.WalkGoal == 1 ? r.WorkNode : r.HomeNode;
                        // Ф17.35: адресная точка цели — дверь (HomePos/WorkPos,
                        // без двери = узел графа), не узел: выход «у адреса»
                        // меряется до двери дома
                        Vector3 goalDoor = r.WalkGoal == 1 ? r.WorkPos : r.HomePos;
                        // Ф17.34: выход «у адреса» — остановка ≤ 120 м пешком
                        // от адресной точки цели; ничего ≤ порога → -1 —
                        // пересадка через соседа Ф17.32 живёт
                        int exitIdx = TransitSim.ExitAddressStop(
                            curLine.StopPos, goalDoor, r.BoardedIdx);
                        if (exitIdx >= 0 && exitIdx != r.BoardedIdx)
                        {
                            int exitNode = curLine.StopNodes[exitIdx];
                            r.Route = PedNet.Route(exitNode, goal);
                            if (r.Route is { Count: >= 2 })
                            {
                                r.Phase = ResPhase.Walk;
                                r.RouteIdx = 0;
                                r.EdgeT = 0f;
                                r.DoorLegTo = goalDoor; // Ф17.35: доводка до двери
                                r.Pos = PedNet.Nodes[exitNode];
                                r.BusRef = null;
                                TransitSim.AlightedTotal++;
                                TransitSim.ExitAddressTotal++;
                                r.Track += r.WalkGoal == 1 ? "off2work@" : "off2home@";
                            }
                        }
                        else if (exitIdx < 0 && _stopGraph != null)
                        {
                            // Ф17.32: пересадка через соседа — линия не
                            // приближает к цели, но сосед обслуживается
                            // другой линией с приближением: выходим и
                            // идём к соседу (AtStop там дождётся её)
                            int curNode = curLine.StopNodes[curIdx];
                            int nb = TransitSim.TransferViaNeighbor(
                                _stopGraph, PedNet, curNode, goal);
                            if (nb >= 0 && nb != curNode)
                            {
                                r.Route = PedNet.Route(curNode, nb);
                                if (r.Route is { Count: >= 2 })
                                {
                                    r.Phase = ResPhase.Walk;
                                    r.RouteIdx = 0;
                                    r.EdgeT = 0f;
                                    r.WalkGoal = 0;
                                    r.TransferNode = nb;
                                    r.Pos = PedNet.Nodes[curNode];
                                    r.BusRef = null;
                                    TransitSim.AlightedTotal++;
                                    TransitSim.TransferTotal++;
                                    r.Track += "transfer@";
                                }
                            }
                        }
                    }
                }
            }

            foreach (var (mm, list) in _resGroups)
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r.Phase == ResPhase.Sleep)
                    {
                        mm.SetInstanceTransform(r.VisIdx, new Transform3D(
                            new Basis(new Vector3(0.001f, 0, 0), new Vector3(0, 0.001f, 0),
                                new Vector3(0, 0, 0.001f)),
                            PedNet.Nodes[r.HomeNode] + Vector3.Up * 1.2f));
                        continue;
                    }
                    var pos = r.Pos + Vector3.Up * 0.02f;
                    if (r.Phase == ResPhase.Walk)
                        pos.Y += MathF.Abs(MathF.Sin(_time * 6.5f + i)) * 0.035f;
                    else if (r.Phase == ResPhase.AtStop)   // Ф17.19: «анимация ожидания» §4.5
                        pos.Y += MathF.Sin(_time * 2f + i) * 0.015f;
                    else if (r.Phase == ResPhase.OnBus)    // Ф17.34: сидячая поза
                    {
                        // сидячий базис по ходу автобуса + присед на сиденье
                        pos -= Vector3.Up * PedSim.SeatDrop;
                        mm.SetInstanceTransform(r.VisIdx,
                            new Transform3D(PedSim.SeatPose(r.Fwd), pos));
                        continue;
                    }
                    mm.SetInstanceTransform(r.VisIdx,
                        new Transform3D(BuildVehicleBasis(r.Fwd), pos));
                }

            // Метрики жителей (GOR_CITY_METRICS=1): фазы/трек приёмки
            _resMetricTimer += dt;
            if (_resMetricTimer >= 10f)
            {
                _resMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable("GOR_CITY_METRICS") == "1")
                {
                    int sleep = 0, home = 0, walk = 0, stop = 0, work = 0;
                    foreach (var r in _residents)
                        switch (r.Phase)
                        {
                            case ResPhase.Sleep: sleep++; break;
                            case ResPhase.Home: home++; break;
                            case ResPhase.Walk: walk++; break;
                            case ResPhase.AtStop: stop++; break;
                            case ResPhase.Work: work++; break;
                        }
                    GD.Print($"[city-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"спят {sleep}, дома {home}, в пути {walk}, " +
                             $"на остановках {stop}, на работе {work} " +
                             $"(жителей {_residents.Count}) | прибытий: " +
                             $"ост. {PedSim.ArrivedStops}, работа {PedSim.ArrivedWork}, " +
                             $"дом {PedSim.ArrivedHome}, ожиданий переходов " +
                             $"{PedSim.CrossingWaits}");
                    GD.Print($"[city-track] житель №0: {_residents[0].Track}");

                    // Ф17.4: метрики ОТ (расписание/пассажиры/выручка)
                    if (System.Environment.GetEnvironmentVariable("GOR_TRANSIT_METRICS") == "1")
                    {
                        int onBus = 0, seated = 0;
                        foreach (var r in _residents)
                            if (r.Phase == ResPhase.OnBus)
                            {
                                onBus++;
                                if (r.BusRef != null) seated++; // Ф17.34: сидят
                            }
                        GD.Print($"[transit-metrics] интервал " +
                                 $"{TransitSim.HeadwayMinutes(_hoursAbs % 24.0):F0} мин: " +
                                 $"посажено {TransitSim.BoardedTotal}, высажено " +
                                 $"{TransitSim.AlightedTotal}, в автобусах {onBus} " +
                                 $"(сидят {seated}), выходов у адреса " +
                                 $"{TransitSim.ExitAddressTotal}, " +
                                 $"выручка {TransitSim.FareRevenue:0} ₡, " +
                                 $"зайцев {TransitSim.FareEvaders}, " +
                                 $"остановок {_stopGraph?.Nodes.Count ?? 0} " +
                                 $"(хабов {_stopGraph?.HubCount ?? 0}), " +
                                 $"перегонов {_stopGraph?.Edges.Count ?? 0}, " +
                                 $"пересадок {TransitSim.TransferTotal}");
                    }
                }
            }
        }

        // --- Ф17.5 (v0.90): EMS-транспорт --------------------------------------

        /// <summary>Спавн юнитов EMS (полиция/скорая/пожарная) на car-путях
        /// + emissive-мигалки над кабинами (патруль тускло / вызов мигает).</summary>
        private void InitEms(List<LivingCity.TrafficPath> paths, bool night)
        {
            _carPaths = paths;
            if (paths is not { Count: > 0 }) return;
            // Ф17.14: индексы путей для заторов (SlowFactor ×0.5 на сегменте)
            _pathIdx = new Dictionary<TrafficPath, int>();
            for (int i98 = 0; i98 < paths.Count; i98++) _pathIdx[paths[i98]] = i98;
            // Ф17.12 (v0.97, GDD §6.2): розыск 4–6 — состав юнитов по звёздам;
            // GOR_WANTED_TEST=N задаёт стартовые звёзды для CI-приёмки
            int wtest = EnvInt("GOR_WANTED_TEST", -1);
            if (wtest >= 0) EmsSim.WantedLevel = Math.Clamp(wtest, 0, 6);
            int stars96 = EmsSim.WantedLevel;
            int pol = Math.Max(EnvInt("GOR_EMS_POLICE", 2), EmsSim.PoliceUnitsFor(stars96));
            SpawnEmsKind(EmsSim.UnitKind.Police, pol,
                new Color[] { new(0.12f, 0.22f, 0.65f), new(0.90f, 0.92f, 0.95f) }, night);
            SpawnEmsKind(EmsSim.UnitKind.Ambulance, EnvInt("GOR_EMS_AMBULANCE", 1),
                new Color[] { new(0.95f, 0.95f, 0.97f) }, night);
            SpawnEmsKind(EmsSim.UnitKind.Firetruck, EnvInt("GOR_EMS_FIRE", 1),
                new Color[] { new(0.78f, 0.12f, 0.10f) }, night);
            SpawnEmsKind(EmsSim.UnitKind.Swat, EmsSim.SwatUnitsFor(stars96),
                new Color[] { new(0.06f, 0.07f, 0.10f), new(0.12f, 0.13f, 0.16f) }, night);
            SpawnEmsKind(EmsSim.UnitKind.Tow, EnvInt("GOR_EMS_TOW", 1),
                new Color[] { new(0.85f, 0.55f, 0.05f) }, night);
            int cPol = 0, cAmb = 0, cFire = 0, cSwat = 0, cTow = 0;
            foreach (var u97 in _emsUnits)
                switch (u97.Kind)
                {
                    case EmsSim.UnitKind.Police: cPol++; break;
                    case EmsSim.UnitKind.Ambulance: cAmb++; break;
                    case EmsSim.UnitKind.Firetruck: cFire++; break;
                    case EmsSim.UnitKind.Swat: cSwat++; break;
                    case EmsSim.UnitKind.Tow: cTow++; break;
                }
            // Ф17.14: детерминированный затор для CI-приёмки (GOR_JAM_TEST=1)
            // — репорт в первом тике StepEms (в маунте _hoursAbs ещё не задан)
            if (EnvInt("GOR_JAM_TEST", 0) == 1)
                _jamTestPending = true;
            GD.Print($"[ems] юниты {_emsUnits.Count} (полиция {cPol}, " +
                     $"скорая {cAmb}, пожарная {cFire}, спецназ {cSwat}, " +
                     $"эвакуатор {cTow}) — розыск {stars96}★: " +
                     $"блок-постов {EmsSim.BlockPostsFor(stars96)}, " +
                     $"деэскалация через {EmsSim.DesescalateSeconds(Math.Max(stars96, 1)):F0} с " +
                     "— GOR_EMS_METRICS=1: метрики");
        }

        private void SpawnEmsKind(EmsSim.UnitKind kind, int count,
            Color[] palette, bool night)
        {
            if (count <= 0) return;
            int spawned = SpawnVehicles(_carPaths, TrafficKind.Car, count,
                palette, night, "ems_" + kind.ToString().ToLowerInvariant());
            if (spawned <= 0 || _groups.Count == 0) return;
            var states = _groups[^1].States;
            for (int i = 0; i < spawned && i < states.Count; i++)
            {
                var veh = states[i];
                var unit = new EmsSim.Unit { Id = _emsUnits.Count, Kind = kind };
                _emsUnits.Add(unit);
                var color = kind switch
                {
                    EmsSim.UnitKind.Police => new Color(0.15f, 0.35f, 1.0f),
                    EmsSim.UnitKind.Swat => new Color(0.25f, 0.28f, 0.38f),
                    EmsSim.UnitKind.Tow => new Color(0.95f, 0.62f, 0.08f),
                    EmsSim.UnitKind.Ambulance => new Color(1.0f, 0.15f, 0.15f),
                    _ => new Color(1.0f, 0.45f, 0.05f),
                };
                var beacon = new MeshInstance3D
                {
                    Mesh = new SphereMesh { Radius = 0.30f, Height = 0.6f },
                };
                beacon.MaterialOverride = new StandardMaterial3D
                {
                    EmissionEnabled = true,
                    Emission = color,
                    EmissionEnergyMultiplier = 0.35f, // патруль
                    AlbedoColor = color,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                AddChild(beacon);
                _emsVisuals.Add(new EmsVisual
                {
                    Unit = unit, Veh = veh, Beacon = beacon, BeaconColor = color,
                });
            }
        }

        /// <summary>Шаг EMS: генерация событий от часов города, диспетчер
        /// авто-112, статусы юнитов (EmsSim — чистая логика), мигалки.</summary>
        private int CountInPhase(ResPhase ph)
        {
            int n = 0;
            if (_residents != null)
                foreach (var r in _residents)
                    if (r.Phase == ph) n++;
            return n;
        }

        /// <summary>Ф17.15: ближайший линк графа манёвров к точке (для
        /// объездов заторов — PickTurn выкидывает джем-линки из жребия).</summary>
        private RoadGraph.LaneLink NearestLink(Vector3 pos)
        {
            if (Graph?.Links is not { Count: > 0 }) return null;
            RoadGraph.LaneLink best = null;
            float bd = float.MaxValue;
            foreach (var l in Graph.Links)
            {
                var mid = RoadGraph.SampleLane(l, l.Total * 0.5f, out _);
                float d = mid.DistanceSquaredTo(pos);
                if (d < bd) { bd = d; best = l; }
            }
            return best;
        }

        private void StepEms(float dt)
        {
            // Ф17.14: диссипация заторов (20 игровых минут, §13.2);
            // GOR_JAM_TEST — джем на пути 0 от текущего игрового времени
            if (_jamTestPending)
            {
                _jamTestPending = false;
                // Ф17.15: детерминированный джем для CI — самый загруженный
                // линк сим-трафика, джем на его самый тяжёлый выход (объезд
                // виден: машины на линке при узле выкидывают джем-выход)
                RoadGraph.LaneLink jamLink = null;
                if (_simCars is { Count: > 0 })
                {
                    // узел, к которому подходит больше всего машин
                    var jn = new Dictionary<RoadGraph.Junction, int>();
                    foreach (var c in _simCars)
                        if (c.Link?.To != null && c.Link.Turns.Count > 0)
                            jn[c.Link.To] = jn.GetValueOrDefault(c.Link.To) + 1;
                    RoadGraph.Junction busyJ = null;
                    int bj = -1;
                    foreach (var kv in jn)
                        if (kv.Value > bj) { bj = kv.Value; busyJ = kv.Key; }
                    // самый «популярный» выход: какой исходящий линк чаще
                    // встречается в поворотах подходящих линков (объезд виден)
                    if (busyJ != null)
                    {
                        var outC = new Dictionary<RoadGraph.LaneLink, int>();
                        foreach (var c in _simCars)
                            if (c.Link?.To == busyJ)
                                foreach (var t in c.Link.Turns)
                                    if (!t.Forbidden && t.Target != null &&
                                        t.Target.From == busyJ)
                                        outC[t.Target] =
                                            outC.GetValueOrDefault(t.Target) + 1;
                        int bo = -1;
                        foreach (var kv in outC)
                            if (kv.Value > bo) { bo = kv.Value; jamLink = kv.Key; }
                        GD.Print($"[jam-test] узел id {busyJ.Id} " +
                                 $"(подходят {bj}), джем-линк — выход, его " +
                                 $"берут {bo} подходов; объездов увидим " +
                                 "в [traffic-metrics]");
                    }
                }
                if (jamLink == null)
                {
                    var p0 = _carPaths[0];
                    jamLink = NearestLink(SamplePath(p0, p0.TotalLen * 0.5f,
                        false, out _));
                }
                TrafficJamSim.Report(0, _hoursAbs, jamLink);
            }
            TrafficJamSim.Step(_hoursAbs);
            // Ф17.13 (v0.98): дождь замедляет юниты и поднимает цены кафе
            bool rain97 = _weatherCur == WeatherSim.WKind.Rain;
            EmsSim.RainSlowdown = rain97;
            EconomySim.RainMarkup = rain97;
            // Ф17.12 (v0.97): деэскалация §6.2 (в v1 видимости игрока нет —
            // глобальный розыск NPC тает по таймеру 30 с × 2^(n−1));
            // сон дома (сброс до 0) — v2, игрока нет
            EmsSim.StepWanted(dt, visible: false);
            // новостная лента §6.2: 6★ — «максимум города + полный блок»
            if (EmsSim.WantedLevel >= 6 && !_wantedNewsPosted)
            {
                _wantedNewsPosted = true;
                TickerPush($"Новость: максимальный розыск — город блокирован " +
                           $"(блок-постов {EmsSim.BlockPostsFor(6)})");
            }
            else if (EmsSim.WantedLevel < 6)
                _wantedNewsPosted = false;
            if (_emsUnits.Count == 0 || _carPaths is not { Count: > 0 }) return;

            // таймер событий — в игровых минутах (1 живая с = 1 игровая мин, GDD §11.3)
            // Ф17.33: свидетель зовёт полицию — волна паники с свидетелями
            // (PanicCalls++) сжимает ожидание события до ≤8 игровых мин и
            // делает его дракой (патруль едет) — работает и при 0★
            if (PedSim.PanicCalls > _panicCallsSeen)
            {
                _panicCallsSeen = PedSim.PanicCalls;
                _emsNextEvent = EmsSim.WitnessCallDelay(_emsNextEvent);
                _emsWitnessFight = true;
                TickerPush("Свидетель вызвал полицию — патруль в пути");
                GD.Print($"[ems-witness] вызовов свидетелей " +
                         $"{PedSim.PanicCalls}: событие через " +
                         $"{_emsNextEvent:F0} игровых мин (Fight, " +
                         $"вместо 40–120 днём)");
            }
            _emsNextEvent -= dt;
            if (_emsNextEvent <= 0)
            {
                _emsRng = _emsRng * 1664525u + 1013904223u;
                // Ф17.7: в дождь вызовы +30 % (интервал /1.3, GDD §9.2)
                _emsNextEvent = EmsSim.NextEventDelay(_hoursAbs % 24.0, _emsRng)
                    / WeatherSim.EmsCalls(_weatherCur);
                _emsRng = _emsRng * 1664525u + 1013904223u;
                uint roll = (_emsRng >> 8) % 100u;
                // Ф17.7: в дождь ДТП ×2 — Crash-зона растёт (30→45 %), Medical сжимается
                uint crashBoundary = 100u - (uint)Math.Min(45f,
                    30f * WeatherSim.AccidentMult(_weatherCur));
                var kind = _emsWitnessFight ? EmsSim.IncKind.Fight
                    : roll < 20u ? EmsSim.IncKind.Fire
                    : roll < 45u ? EmsSim.IncKind.Fight
                    : roll < crashBoundary ? EmsSim.IncKind.Medical
                    : EmsSim.IncKind.Crash;
                _emsWitnessFight = false;   // Ф17.33: звонок обработан
                int jamPath98 = (int)((_emsRng >> 12) % (uint)_carPaths.Count);
                var path = _carPaths[jamPath98];
                var pos = SamplePath(path, path.TotalLen * 0.5f, false, out _);
                var inc = EmsSim.Report(kind, pos, _hoursAbs % 24.0, _emsIncidentId++);
                _emsIncidents.Add(inc);
                if (kind == EmsSim.IncKind.Crash)   // §6.6: ДТП → затор
                    TrafficJamSim.Report(jamPath98, _hoursAbs, NearestLink(pos));
                EmsSim.DispatchAll(inc, _emsUnits,
                    u =>
                    {
                        foreach (var ev in _emsVisuals)
                            if (ev.Unit == u)
                                return SamplePath(ev.Veh.Path, ev.Veh.Dist,
                                    ev.Veh.Dir < 0f, out _);
                        return Vector3.Zero;
                    });
            }

            foreach (var ev in _emsVisuals)
            {
                var unit = ev.Unit;
                var pos = SamplePath(ev.Veh.Path, ev.Veh.Dist, ev.Veh.Dir < 0f, out _);
                EmsSim.Incident inc = null;
                if (unit.IncidentId >= 0)
                    foreach (var i in _emsIncidents)
                        if (i.Id == unit.IncidentId) { inc = i; break; }
                float dist = inc != null ? pos.DistanceTo(inc.Pos) : 999f;
                EmsSim.StepUnit(unit, inc, dt, dist);
                var mat = (StandardMaterial3D)ev.Beacon.MaterialOverride;
                bool active = unit.State is EmsSim.UnitState.Dispatched
                    or EmsSim.UnitState.OnScene;
                mat.EmissionEnergyMultiplier = active
                    ? 1.2f + 1.3f * MathF.Abs(MathF.Sin(_time * 7f + unit.Id))
                    : 0.35f;
                ev.Beacon.GlobalPosition = pos + Vector3.Up * 2.6f;
            }

            _emsMetricTimer += dt;
            if (_emsMetricTimer < 10f) return;
            _emsMetricTimer = 0f;
            if (System.Environment.GetEnvironmentVariable("GOR_EMS_METRICS") != "1")
                return;
            int idle = 0, disp = 0, scene = 0;
            foreach (var u in _emsUnits)
                switch (u.State)
                {
                    case EmsSim.UnitState.Idle: idle++; break;
                    case EmsSim.UnitState.Dispatched: disp++; break;
                    case EmsSim.UnitState.OnScene: scene++; break;
                }
            float avgTravel = EmsSim.TravelN > 0
                ? EmsSim.TravelSum / EmsSim.TravelN : 0f;
            GD.Print($"[ems-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                     $"событий {EmsSim.EventsTotal} (решено {EmsSim.ResolvedTotal}), " +
                     $"юниты: патруль {idle}, в пути {disp}, на месте {scene}; " +
                     $"ср. в пути {avgTravel:F0} с; розыск {EmsSim.WantedLevel}★ " +
                     $"(зайцев {EmsSim.WantedRegistry}), задержаний " +
                     $"{EmsSim.ArrestsTotal}/{EmsSim.PursuitsTotal}, штрафы " +
                     $"{EmsSim.FineMoney + EmsSim.HoaxFines * 20} ₡, " +
                     $"заторов {TrafficJamSim.ActiveCount}/{TrafficJamSim.JamsTotal} " +
                     $"(диссипация 20 мин), школа ×{PedSim.SchoolFactor(_hoursAbs % 24.0, PedSim.WeekdayFromHours(_hoursAbs)):F1}, " +
                     $"дворы ×{PedSim.YardFactor(_hoursAbs % 24.0, PedSim.WeekdayFromHours(_hoursAbs)):F1}" +
                     $", школьников {_studentsCount}/{(_residents?.Count ?? 0)} " +
                     $"(в школе сейчас {CountInPhase(ResPhase.AtSchool)}, " +
                     $"приходов {PedSim.ArrivedSchool})");
        }

        // --- Ф17.6 (v0.91): экономика города -----------------------------------

        /// <summary>Суточный roll-up бюджета (выручка ОТ + штрафы − содержание),
        /// недельная аренда, метрики GOR_ECON_METRICS (GDD §8.6 — фон).</summary>
        private void StepEconomy(float dt)
        {
            if (_residents == null || _residents.Count == 0) return;
            double hoursAbs = _hoursAbs;
            int day = (int)(hoursAbs / 24.0);

            if (day != _econLastDay) // и в день 0 (CI стартует с 13:30 — ловушка day>0)
            {
                _econLastDay = day;
                // приход: дельта выручки ОТ и штрафов полиции за сутки
                float fare = TransitSim.FareRevenue - _econPrevFare;
                float fines = EmsSim.FineMoney + EmsSim.HoaxFines * 20f
                    - _econPrevFines;
                _econPrevFare = TransitSim.FareRevenue;
                _econPrevFines = EmsSim.FineMoney + EmsSim.HoaxFines * 20f;
                EconomySim.RollUpCity(fare, MathF.Max(fines, 0f));
                EconomySim.CollectTax(EnvInt("GOR_ECON_SHOPS", 12));
                // расход: содержание служб и автопарка
                int police = 0, amb = 0, fire = 0;
                foreach (var u in _emsUnits)
                    switch (u.Kind)
                    {
                        case EmsSim.UnitKind.Police:
                        case EmsSim.UnitKind.Swat: police++; break;
                        case EmsSim.UnitKind.Ambulance: amb++; break;
                        case EmsSim.UnitKind.Firetruck:
                        case EmsSim.UnitKind.Tow: fire++; break;
                    }
                EconomySim.ChargeUpkeep(police, amb, fire);
                EconomySim.ChargeTransit(_busLines.Count,
                    EnvInt("GOR_TAXI_COUNT", 20));
            }

            // аренда раз в игровую неделю: доля дома на каждого жильца
            int week = (int)(hoursAbs / 168.0);
            if (week != _econLastWeek && week > 0)
            {
                _econLastWeek = week;
                var members = new Dictionary<int, int>();
                foreach (var r in _residents)
                    members[r.Household] = members.GetValueOrDefault(r.Household) + 1;
                foreach (var r in _residents)
                    EconomySim.TryRent(ref r.Wallet,
                        EconomySim.RentShare(members.GetValueOrDefault(r.Household, 1)));
            }

            _econMetricTimer += dt;
            if (_econMetricTimer < 10f) return;
            _econMetricTimer = 0f;
            if (System.Environment.GetEnvironmentVariable("GOR_ECON_METRICS") != "1")
                return;
            float avgWallet = EconomySim.WalletSum / _residents.Count;
            GD.Print($"[econ-metrics] t_city={hoursAbs % 24.0:F1} ч: бюджет " +
                     $"{EconomySim.CityBudget:0} ₡ (ОТ +{EconomySim.TransitIncome:0}, " +
                     $"штрафы +{EconomySim.FinesIncome:0}, налоги " +
                     $"+{EconomySim.TaxesIncome:0}, службы −{EconomySim.EmsCost:0}, " +
                     $"автопарк −{EconomySim.TransitCost:0}); ср. кошелёк жителя " +
                     $"{avgWallet:F0} ₡, обедов {EconomySim.LunchCount}, аренда " +
                     $"{EconomySim.RentPaidCount}/{EconomySim.RentDebtors}; " +
                     $"автопарк {(EconomySim.TransitProfitable() ? "окупается" : "в убытке")}");
        }

        // --- Ф17.7 (v0.92): погода ----------------------------------------------

        /// <summary>Фронт погоды по сиду и часам города (WeatherSim, GDD §9.2):
        /// смена визуального пресета через мост в Main, эффекты на симуляции,
        /// метрики GOR_WEATHER_METRICS.</summary>
        private void StepWeather(float dt)
        {
            var kind = WeatherSim.At(_weatherSeed, _hoursAbs,
                System.Environment.GetEnvironmentVariable("GOR_WEATHER"));
            int k = (int)kind;
            if (k != _weatherLastKind)
            {
                if (_weatherLastKind != -1) _weatherFrontChanges++;
                _weatherLastKind = k;
                WeatherRequest = k; // мост: Main._Process вызовет SetWeather
                if (_weatherFrontChanges > 0)
                    GD.Print($"[weather] фронт: {WeatherSim.Ru(kind)} " +
                             $"(смен {_weatherFrontChanges})");
            }
            _weatherCur = kind;

            _weatherMetricTimer += dt;
            if (_weatherMetricTimer < 10f) return;
            _weatherMetricTimer = 0f;
            if (System.Environment.GetEnvironmentVariable("GOR_WEATHER_METRICS") != "1")
                return;
            GD.Print($"[weather-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                     $"{WeatherSim.Ru(kind)} — скорость машин " +
                     $"×{WeatherSim.SpeedFactor(kind):F2}, пешеходы скрыты " +
                     $"{WeatherSim.HiddenPct(kind):0}%, вызовы " +
                     $"×{WeatherSim.EmsCalls(kind):F1}, ДТП " +
                     $"×{WeatherSim.AccidentMult(kind):F0}, спрос такси " +
                     $"×{WeatherSim.TaxiDemand(kind):F0}; смен фронта " +
                     $"{_weatherFrontChanges}");
        }

        // --- Ф17.8 (v0.93): интерактив §7 — витрины, банкоматы, остановки -----

        /// <summary>Интерактив §7.1–7.2: ближайший объект ≤2.5 м пешком —
        /// подсказка «[E] …»; E открывает меню: витрина — покупка (1–6),
        /// банкомат — снять/положить, остановка — расписание интервалов §9.1.
        /// CI: GOR_AUTOBUY=1 — автопокупка (та же EconomySim.Purchase),
        /// GOR_MENU_OPEN=shop|atm|stop — открытое меню для кадра,
        /// GOR_INTERACT_METRICS=1 — метрики раз в 10 с.</summary>
        private void StepInteraction(float dt)
        {
            if (!_autoBuyDone &&
                System.Environment.GetEnvironmentVariable("GOR_AUTOBUY") == "1" &&
                _time >= 25f)
            {
                _autoBuyDone = true;
                (string nm, float nmPr) = EconomySim.ShopMenu[1]; // кофе 3 ₡ (§8.1)
                float pr = EconomySim.CafePrice(nmPr);   // Ф17.13: +10 % в дождь
                bool ok = EconomySim.Purchase(pr);
                GD.Print($"[shop-metrics] CI-автопокупка: {nm} {pr:0.0} ₡ → " +
                    $"{(ok ? "ok" : "отказ")}; кошелёк {EconomySim.PlayerWallet:0.0} ₡, " +
                    $"банк {EconomySim.PlayerBank:0} ₡, выручка витрин " +
                    $"{EconomySim.ShopRevenue:0} ₡, покупок {EconomySim.Purchases}");
            }

            _interactMetricTimer += dt;
            if (_interactMetricTimer >= 10f)
            {
                _interactMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable("GOR_INTERACT_METRICS") == "1")
                {
                    int nShop = 0, nAtm = 0, nStop = 0;
                    foreach (var it in _interactables)
                        if (it.Kind == "shop") nShop++; else if (it.Kind == "atm") nAtm++; else nStop++;
                    GD.Print($"[interact-metrics] интераблы {_interactables.Count} " +
                        $"(shop {nShop}, atm {nAtm}, stop {nStop}); покупок " +
                        $"{EconomySim.Purchases}, выручка {EconomySim.ShopRevenue:0} ₡, " +
                        $"кошелёк {EconomySim.PlayerWallet:0} ₡, банк {EconomySim.PlayerBank:0} ₡");
                }
            }

            bool e = Input.IsKeyPressed(Key.E);
            bool esc = Input.IsKeyPressed(Key.Escape);
            bool interactable = (e && !_ePrev) || (esc && !_escPrev);

            if (_interactMenu.Length > 0)
            {
                if (interactable) CloseMenu();
                else if (_interactMenu == "shop")
                {
                    for (int n = 1; n <= EconomySim.ShopMenu.Length; n++)
                    {
                        bool k = Input.IsKeyPressed((Key)((int)Key.Key1 + n - 1));
                        if (k && !_numPrev[n])
                        {
                            (string nm, float pr0) = EconomySim.ShopMenu[n - 1];
                            float pr = EconomySim.CafePrice(pr0);   // Ф17.13
                            RefreshMenu();
                            ShowToast(EconomySim.Purchase(pr)
                                ? $"Куплено: {nm} ({pr:0.0} ₡) — кошелёк {EconomySim.PlayerWallet:0} ₡"
                                : $"Не хватает ₡: «{nm}» стоит {pr:0.0} ₡, на кошельке {EconomySim.PlayerWallet:0} ₡");
                            _numPrev[n] = k;
                            break;
                        }
                        _numPrev[n] = k;
                    }
                }
                else if (_interactMenu == "atm")
                {
                    bool k1 = Input.IsKeyPressed(Key.Key1);
                    bool k2 = Input.IsKeyPressed(Key.Key2);
                    if (k1 && !_numPrev[1])
                    {
                        RefreshMenu();
                        ShowToast(EconomySim.Atm(EconomySim.AtmOp.Withdraw, 50f)
                            ? $"Снято 50 ₡ — кошелёк {EconomySim.PlayerWallet:0} ₡, банк {EconomySim.PlayerBank:0} ₡"
                            : $"Снятие невозможно: на счёте {EconomySim.PlayerBank:0} ₡");
                    }
                    else if (k2 && !_numPrev[2])
                    {
                        RefreshMenu();
                        ShowToast(EconomySim.Atm(EconomySim.AtmOp.Deposit, 50f)
                            ? $"Внесено 50 ₡ — кошелёк {EconomySim.PlayerWallet:0} ₡, банк {EconomySim.PlayerBank:0} ₡"
                            : $"Внесение невозможно: на кошельке {EconomySim.PlayerWallet:0} ₡");
                    }
                    _numPrev[1] = k1;
                    _numPrev[2] = k2;
                }
            }
            else
            {
                // §7.1.3: радиус 2.5 м пешком; в автобусе интеракция выключена
                int best = -1;
                float bestD = 2.5f;
                if (PlayerPresent && !PlayerInBus)
                    for (int i = 0; i < _interactables.Count; i++)
                    {
                        float d = (_interactables[i].Pos - PlayerPos).Length();
                        if (d < bestD) { bestD = d; best = i; }
                    }
                _interactTarget = best;
                if (best >= 0)
                {
                    var it = _interactables[best];
                    _hintText = it.Kind == "shop" ? $"[E] Купить — {it.Label}"
                        : it.Kind == "atm" ? $"[E] {it.Label}"
                        : $"[E] Расписание — {it.Label}";
                    if (e && !_ePrev) OpenMenu(it.Kind, it.Label);
                }
                else _hintText = "";
                if (_taxiHint.Length > 0)   // Ф17.16: смена таксиста поверх
                    _hintText = _hintText.Length > 0
                        ? _taxiHint + "\n" + _hintText
                        : _taxiHint;
                if (_busHint.Length > 0)    // Ф17.17: смена автобусника
                    _hintText = _hintText.Length > 0
                        ? _busHint + "\n" + _hintText
                        : _busHint;
                if (_courierHint.Length > 0)   // Ф17.18: смена курьера поверх
                    _hintText = _hintText.Length > 0
                        ? _courierHint + "\n" + _hintText
                        : _courierHint;
                if (_fireHint.Length > 0)      // Ф17.23: смена пожарного поверх
                    _hintText = _hintText.Length > 0
                        ? _fireHint + "\n" + _hintText
                        : _fireHint;
                if (_medHint.Length > 0)       // Ф17.24: смена медика поверх
                    _hintText = _hintText.Length > 0
                        ? _medHint + "\n" + _hintText
                        : _medHint;
                if (_polHint.Length > 0)       // Ф17.25: смена полицейского поверх
                    _hintText = _hintText.Length > 0
                        ? _polHint + "\n" + _hintText
                        : _polHint;
                if (_shopHint.Length > 0)      // Ф17.26: смена продавца поверх
                    _hintText = _hintText.Length > 0
                        ? _shopHint + "\n" + _hintText
                        : _shopHint;

                // приёмка кадров: принудительно открытое меню
                if (_forceMenuKind.Length > 0 && _interactables.Count > 0)
                {
                    int idx = -1;
                    for (int i = 0; i < _interactables.Count; i++)
                        if (_interactables[i].Kind == _forceMenuKind) { idx = i; break; }
                    if (idx >= 0)
                    {
                        _interactTarget = idx;
                        OpenMenu(_forceMenuKind, _interactables[idx].Label);
                    }
                    _forceMenuKind = "";
                }
            }
            _ePrev = e;
            _escPrev = esc;
            if (_toastTimer > 0f) _toastTimer -= dt;
            UpdateInteractHud();
        }

        private void OpenMenu(string kind, string label)
        {
            _interactMenu = kind;
            _menuLabel = label;
            RefreshMenu();
        }

        private void CloseMenu()
        {
            _interactMenu = "";
            _menuText = "";
            _menuLabel = "";
        }

        /// <summary>Текст меню по типу объекта (§7.2).</summary>
        private void RefreshMenu()
        {
            if (_interactMenu == "shop")
            {
                var sb = new System.Text.StringBuilder();
                sb.Append($"Меню «{_menuLabel}» — кошелёк {EconomySim.PlayerWallet:0} ₡\n");
                for (int i = 0; i < EconomySim.ShopMenu.Length; i++)
                    sb.Append($"{i + 1}. {EconomySim.ShopMenu[i].Name} — {EconomySim.ShopMenu[i].Price:0} ₡\n");
                sb.Append("[1–6] купить · [E]/[Esc] закрыть");
                _menuText = sb.ToString();
            }
            else if (_interactMenu == "atm")
            {
                _menuText = $"Банкомат — счёт {EconomySim.PlayerBank:0} ₡, кошелёк {EconomySim.PlayerWallet:0} ₡\n" +
                    "1. снять 50 ₡\n2. положить 50 ₡\n[1/2] операция · [E]/[Esc] закрыть";
            }
            else if (_interactMenu == "stop")
            {
                float iv = EconomySim.TransitIntervalMin(_hoursAbs % 24.0);
                _menuText = $"Остановка ОТ ({_hoursAbs % 24.0:F0} ч)\n" +
                    $"Интервал прибытия: {iv:0} мин (GDD §9.1)\n" +
                    "Сесть: подойди к остановившемуся автобусу [Ф17.4]\n" +
                    "[E]/[Esc] закрыть";
            }
        }

        /// <summary>HUD-лейбл интеракции (лениво): тост > меню > подсказка.</summary>
        private void UpdateInteractHud()
        {
            if (_interactLayer == null)
            {
                _interactLayer = new CanvasLayer { Layer = 5 };
                _interactLabel = new Label();
                var ls = new LabelSettings
                {
                    FontSize = 15,
                    FontColor = new Color(1f, 0.96f, 0.85f),
                    OutlineSize = 6,
                    OutlineColor = new Color(0f, 0f, 0f, 0.9f),
                };
                _interactLabel.LabelSettings = ls;
                _interactLabel.Position = new Vector2(16, 106);
                AddChild(_interactLayer);
            }
            string text = _interactMenu.Length > 0 ? _menuText : _hintText;
            if (_toastTimer > 0f && _toastText.Length > 0)
                text = text.Length > 0 ? _toastText + "\n" + text : _toastText;
            if (_interactLabel.Text != text) _interactLabel.Text = text;
        }

        /// <summary>Тост игроку + запись в ленту города (Ф17.9).</summary>
        private void ShowToast(string text)
        {
            _toastText = text;
            _toastTimer = 3f;
            TickerPush(text);
        }

        /// <summary>Ф17.11 (v0.96): выгрузка ленты города для сейва.</summary>
        public string[] TickerDump()
        {
            var out95 = new string[_ticker.Count];
            for (int i = 0; i < _ticker.Count; i++) out95[i] = _ticker[i].Text;
            return out95;
        }

        /// <summary>Ф17.11 (v0.96): восстановление ленты из сейва.</summary>
        public void RestoreTicker(string[] items)
        {
            _ticker.Clear();
            foreach (var t in items)
                if (!string.IsNullOrEmpty(t)) _ticker.Add((t, _hoursAbs));
        }

        /// <summary>Ф17.9 (v0.94): лента города (M6) — смена окна спроса §9.1
        /// и фронта погоды; HUD-лейбл последних 3 событий (создаётся в
        /// UpdateInteractHud); GOR_TICKER_METRICS=1 — печать раз в 10 с.</summary>
        private void StepTicker(float dt)
        {
            string win = EconomySim.DemandWindowName(_hoursAbs % 24.0);
            if (_tickerWindow.Length == 0)
            {
                _tickerWindow = win;
                TickerPush($"Старт города: {win}");
            }
            else if (win != _tickerWindow)
            {
                _tickerWindow = win;
                TickerPush(win);
            }
            if (_weatherCur != _tickerWeatherPrev)
            {
                string w = _weatherCur switch
                {
                    WeatherSim.WKind.Rain => "дождь: торможение +30 %",
                    WeatherSim.WKind.Fog => "туман: скорость −40 %",
                    WeatherSim.WKind.Overcast => "облачно",
                    _ => "ясно",
                };
                TickerPush($"Погода: {w}");
                _tickerWeatherPrev = _weatherCur;
            }

            _tickerMetricTimer += dt;
            if (_tickerMetricTimer >= 10f)
            {
                _tickerMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable("GOR_TICKER_METRICS") == "1")
                {
                    var sb = new System.Text.StringBuilder("[ticker-metrics] ");
                    for (int i = Math.Max(0, _ticker.Count - 3); i < _ticker.Count; i++)
                        sb.Append(_ticker[i].Text).Append(" | ");
                    GD.Print(sb.ToString());
                }
            }

            if (_tickerLabel == null)
            {
                // Ф17.10 (v0.95): свой слой — лента видна в кадрах без
                // интеракций/игрока (поза-кадры GOR_POSE)
                _tickerLayer = new CanvasLayer { Layer = 4 };
                _tickerLabel = new Label();
                _tickerLabel.LabelSettings = new LabelSettings
                {
                    FontSize = 14,
                    FontColor = new Color(0.9f, 0.93f, 1f),
                    OutlineSize = 5,
                    OutlineColor = new Color(0f, 0f, 0f, 0.9f),
                };
                _tickerLabel.Position = new Vector2(16, 790);
                _tickerLayer.AddChild(_tickerLabel);
                AddChild(_tickerLayer);
            }
            if (_tickerLabel != null)
            {
                var sb2 = new System.Text.StringBuilder();
                for (int i = Math.Max(0, _ticker.Count - 3); i < _ticker.Count; i++)
                    sb2.AppendLine(_ticker[i].Text);
                string txt = sb2.ToString().TrimEnd();
                if (_tickerLabel.Text != txt) _tickerLabel.Text = txt;
            }
        }

        /// <summary>Ближайшая остановка маршрута к позиции автобуса (dist).</summary>
        private static int NearestStopIdx(BusLine line, float dist)
        {
            int best = 0;
            float bestD = float.MaxValue;
            for (int i = 0; i < line.StopDists.Length; i++)
            {
                float d = MathF.Abs(line.StopDists[i] - dist);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        // Ф17.4: игрок-пассажир автобуса (E — сесть у остановившегося, E — выйти)
        private VehicleState _playerBus;
        private bool _lastPlayerE;

        // Ф17.16 (v0.101, GDD §8.2/§5.7): смена «таксист» — заказы на
        // телефон, тариф 5 ₡ + 2 ₡/км (§8.5), оценка «вовремя + гладко»
        private TaxiShift _taxiShift = new();
        private PlayerAgentNode _taxiAgent;
        private int _taxiOrderId;
        private uint _taxiRng = 20261212u;
        private float _taxiPrevSpeed, _taxiHarshCool, _taxiSpawnTimer;
        private double _taxiMetricTimer;
        private double _riverMetricTimer;   // Ф17.22: метрики речного ОТ
        private bool _taxiPainted, _taxiRPrev, _taxiEPrev;
        private MeshInstance3D _taxiMark;
        private MeshInstance3D _taxiPaxStanding, _taxiPaxSeated;   // Ф17.19: 3D-пассажир такси
        private readonly List<MeshInstance3D> _busPax = new();     // Ф17.19: пассажиры в салоне автобуса
        private string _taxiHint = "";

        // Ф17.17 (v0.102, GDD §8.2/§9.1): смена «водитель автобуса» —
        // реальный маршрут по расписанию, [E] двери, вовремя на остановках
        private BusShift _busShift;
        private BusLine _busJobLine;
        private PlayerAgentNode _busAgent;
        private bool _busSpawned, _busEPrev;
        private double _busDoorBoardTimer, _busMetricTimer;
        private Vector3[] _busPathSamples;
        private float[] _busSampleCum;
        private int _busProjMax;   // монотонная проекция (только вперёд)
        private string _busHint = "";

        public void StepPlayerBus(PlayerAgentNode agent, double delta)
        {
            bool e = Input.IsKeyPressed(Key.E);
            bool pressed = e && !_lastPlayerE;
            _lastPlayerE = e;
            if (_busLines.Count == 0) return;

            if (agent.InBusRide)
            {
                if (_playerBus != null)
                {
                    var bp = SamplePath(_playerBus.Path, _playerBus.Dist,
                        _playerBus.Dir < 0f, out _);
                    agent.BusRidePos = bp + Vector3.Up * 1.2f;
                    if (_playerBus.DwellTimer > 0f && pressed)
                    {
                        agent.EndBusRide(bp + Vector3.Up * 1.7f);
                        _playerBus = null;
                        TransitSim.AlightedTotal++;
                    }
                }
                else
                {
                    agent.EndBusRide(agent.BusRidePos); // автобус исчез
                }
                return;
            }
            if (!pressed) return;
            var pp = agent.Cam != null ? agent.Cam.PedPos : Vector3.Zero;
            foreach (var line in _busLines)
            {
                var b = line.Bus;
                if (b.DwellTimer <= 0f) continue;
                var bp = SamplePath(b.Path, b.Dist, b.Dir < 0f, out _);
                if (bp.DistanceSquaredTo(new Vector3(pp.X, bp.Y, pp.Z)) < 8f * 8f)
                {
                    agent.StartBusRide(bp + Vector3.Up * 1.2f);
                    _playerBus = b;
                    TransitSim.BoardedTotal++;
                    TransitSim.FaresPaid++;
                    TransitSim.FareRevenue += TransitSim.FarePrice;
                    break;
                }
            }
        }

        /// <summary>Ф17.16: шаг смены таксиста (Main зовёт рядом с
        /// StepPlayerBus). Смена начинается со входом в ТС, закрывается
        /// выходом; заказы на телефон (R — взять, E — посадка/высадка).</summary>
        public void StepTaxiJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_TAXI_JOB") == "1";
            if (!job || agent?.Car == null) return;
            _taxiAgent = agent;
            float dt = (float)delta;
            double dtH = delta / 60.0;   // §9.1: 1 с = 1 игровая минута
            float prevSpeed = _taxiPrevSpeed;
            _taxiPrevSpeed = MathF.Abs(agent.Car.Speed);

            if (agent.InCar && !_taxiShift.Active)
            {
                _taxiShift = new TaxiShift
                { Active = true, StartHours = _hoursAbs };
                if (!_taxiPainted)
                {
                    agent.PaintTaxi();   // §5.7: жёлтый кузов + знак
                    _taxiPainted = true;
                }
                ShowToast("Смена таксиста: заказы придут на телефон [R]");
                GD.Print("[taxi] смена начата (GOR_TAXI_JOB=1, " +
                         "тариф 5 ₡ + 2 ₡/км §8.5" +
                         $"{TaxiShiftSim.MultLabel(_hoursAbs)}" + ")");
            }
            else if (!agent.InCar && _taxiShift.Active)
            {
                float pay = TaxiShiftSim.EndShift(_taxiShift);
                EconomySim.PlayerWallet += pay;
                float total = pay + _taxiShift.FaresSum + _taxiShift.BonusSum;
                ShowToast($"Смена закрыта: итого +{total:0.0} ₡, " +
                          $"доставок {_taxiShift.Delivered}");
                GD.Print($"[taxi-metrics] смена закрыта: заказов " +
                         $"{_taxiShift.Issued}, доставок {_taxiShift.Delivered}, " +
                         $"просрочено {_taxiShift.Expired}, вовремя " +
                         $"{_taxiShift.OnTime}/{Math.Max(_taxiShift.Delivered, 1)}, " +
                         $"гладких {_taxiShift.Smooth}, тарифы " +
                         $"{_taxiShift.FaresSum:0.0} ₡, бонусы " +
                         $"{_taxiShift.BonusSum:0.0} ₡, база {pay:0} ₡, " +
                         $"пробег {_taxiShift.OdometerM / 1000f:0.0} км, " +
                         $"итого +{total:0.0} ₡");
                ClearTaxiPax();
                HideTaxiMark();
                _taxiHint = "";
                return;
            }
            if (!_taxiShift.Active) return;

            var sh = _taxiShift;
            var carPos = new Vector2(agent.Car.Pos.X, agent.Car.Pos.Y);
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_TAXI_DEMO") == "1";
            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_taxiEPrev;
            _taxiEPrev = eKey;
            bool rKey = Input.IsKeyPressed(Key.R);
            bool rPress = rKey && !_taxiRPrev;
            _taxiRPrev = rKey;
            if (demo) ePress = rPress = false;   // демо: без клавиш

            // резкое торможение с пассажиром — «негладко» (оценка §8.2)
            _taxiHarshCool -= dt;
            if (sh.Current is { State: TaxiRideState.Aboard } &&
                prevSpeed - _taxiPrevSpeed > 4.5f && _taxiHarshCool <= 0f)
            {
                sh.HarshBrakes++;
                _taxiHarshCool = 2f;
            }

            if (TaxiShiftSim.ExpireStale(sh, _hoursAbs) > 0)
                ShowToast("Заказ просрочен — пассажир ушёл");

            // спавнер заказов: свободен — через паузу новый (демо — сразу)
            if (sh.Current == null)
            {
                _taxiSpawnTimer += dt;
                float gap = demo ? 0.8f : 6f;
                if (_taxiSpawnTimer >= gap &&
                    PedNet is { Nodes.Count: > 8 })
                {
                    _taxiSpawnTimer = 0f;
                    var pts = demo
                        ? DemoOrderPoints(agent.Car)
                        : PickOrderPoints(carPos);
                    if (pts.HasValue)
                    {
                        var o = TaxiShiftSim.MakeOrder(++_taxiOrderId,
                            pts.Value.Pickup, pts.Value.Drop, _hoursAbs);
                        sh.Issued++;
                        if (demo) TaxiShiftSim.Accept(sh, o, _hoursAbs);
                        _taxiPendingOrder = demo ? null : o;
                        _taxiPending = _taxiPendingOrder != null;
                    }
                }
            }

            // телефон: взять заказ [R] (v1: один активный заказ)
            string phoneLine = _taxiPending && _taxiPendingOrder != null &&
                sh.Current == null
                ? $"[R] ВЗЯТЬ ЗАКАЗ №{_taxiPendingOrder.Id} · " +
                  $"{_taxiPendingOrder.DistanceM / 1000f:F1} км · " +
                  $"{_taxiPendingOrder.Fare:0.0} ₡"
                : "";
            if (_taxiPending && _taxiPendingOrder != null &&
                sh.Current == null && rPress &&
                TaxiShiftSim.Accept(sh, _taxiPendingOrder, _hoursAbs))
            {
                _taxiPending = false;
                _taxiPendingOrder = null;
                ShowToast($"Заказ №{sh.Current.Id} принят — к пассажиру");
            }

            // фазы заказа: к пассажиру / везём; HUD — две строки
            string taxiLine = "";
            if (sh.Current is { } cur)
            {
                float dPu = carPos.DistanceTo(cur.Pickup);
                float dDr = carPos.DistanceTo(cur.Drop);
                if (cur.State == TaxiRideState.ToPickup && dPu < 12f &&
                    (ePress || demo))
                {
                    TaxiShiftSim.ArrivePickup(sh);
                    ShowToast($"Пассажир сел (заказ №{cur.Id}) — " +
                              $"к адресу {dDr:F0} м");
                }
                else if (cur.State == TaxiRideState.Aboard && dDr < 12f &&
                         (ePress || demo))
                {
                    var (fare, bonus, onTime) =
                        TaxiShiftSim.ArriveDrop(sh, _hoursAbs);
                    EconomySim.PlayerWallet += fare + bonus;
                    ShowToast(onTime
                        ? $"Заказ №{cur.Id}: +{fare:0.0} ₡ +бонус {bonus:0.0} ₡ (вовремя)"
                        : $"Заказ №{cur.Id}: +{fare:0.0} ₡ (опоздал)");
                }

                taxiLine = cur.State == TaxiRideState.ToPickup
                    ? $"ТАКСИ №{cur.Id} · {cur.Fare:0.0} ₡" +
                      $"{TaxiShiftSim.MultLabel(_hoursAbs)} · " +
                      $"пассажир {dPu:F0} м" +
                      (dPu < 12f ? " [E] посадка" : "")
                    : $"ТАКСИ №{cur.Id} · счёт " +
                      $"{TaxiShiftSim.MeterFare(cur, sh.RideM):0.0} ₡ " +
                      $"(из {cur.Fare:0.0}) · адрес {dDr:F0} м" +
                      (dDr < 12f ? " [E] высадка" : "");
                ShowTaxiMark(cur.State == TaxiRideState.ToPickup
                    ? cur.Pickup : cur.Drop,
                    cur.State == TaxiRideState.ToPickup);
            }
            else HideTaxiMark();
            StepTaxiPax(agent, sh, carPos);   // Ф17.19: 3D-пассажир
            // Ф17.21: таксометр-одометр — пробег за кадр (задний ход не мотает)
            TaxiShiftSim.DriveMeters(sh, MathF.Max(agent.Car.Speed, 0f) * dt);
            _taxiHint = taxiLine.Length > 0
                ? (phoneLine.Length > 0 ? taxiLine + "\n" + phoneLine : taxiLine)
                : phoneLine;

            // метрики смены (GOR_TAXI_METRICS=1, раз в 10 с)
            _taxiMetricTimer += dt;
            if (_taxiMetricTimer >= 10f)
            {
                _taxiMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_TAXI_METRICS") == "1")
                    GD.Print($"[taxi-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"заказов {sh.Issued}, принят/доставлено " +
                             $"{sh.Accepted}/{sh.Delivered}, просрочено " +
                             $"{sh.Expired}, вовремя {sh.OnTime}, гладких " +
                             $"{sh.Smooth}, пробег {sh.OdometerM / 1000f:0.0} км, " +
                             $"{sh.Smooth}, тарифы {sh.FaresSum:0.0} ₡, " +
                             $"бонусы {sh.BonusSum:0.0} ₡, кошелёк " +
                             $"{EconomySim.PlayerWallet:0.0} ₡");
            }
        }

        private TaxiOrder _taxiPendingOrder;
        private bool _taxiPending;

        /// <summary>Точка заказа у узлов пешеходной сети: пассажир — житель
        /// у своей остановки/дома; адрес — другой узел ≥ 300 м (детерминизм).</summary>
        private (Vector2 Pickup, Vector2 Drop)? PickOrderPoints(Vector2 car)
        {
            for (int a = 0; a < 12; a++)
            {
                _taxiRng = _taxiRng * 1664525u + 1013904223u;
                int ri = (int)((_taxiRng >> 8) % (uint)_residents.Count);
                var r = _residents[ri];
                int pn = r.StopNode >= 0 ? r.StopNode : r.HomeNode;
                if (pn < 0) continue;
                var pu = PedNet.Nodes[pn];
                var pu2 = new Vector2(pu.X, pu.Z);
                float dCar = pu2.DistanceTo(car);
                if (dCar < 60f || dCar > 600f) continue;
                _taxiPuY = pu.Y;
                for (int b = 0; b < 12; b++)
                {
                    _taxiRng = _taxiRng * 1664525u + 1013904223u;
                    int di = (int)((_taxiRng >> 8) % (uint)_residents.Count);
                    var r2 = _residents[di];
                    int dn = r2.HomeNode >= 0 ? r2.HomeNode : r2.StopNode;
                    if (dn < 0) continue;
                    var dr = PedNet.Nodes[dn];
                    var dr2 = new Vector2(dr.X, dr.Z);
                    float dRide = pu2.DistanceTo(dr2);
                    if (dRide < 300f || dRide > 1800f) continue;
                    _taxiDrY = dr.Y;
                    return (pu2, dr2);
                }
            }
            return null;
        }

        /// <summary>Демо-приёмка: пассажир и адрес по курсу машины —
        /// автопрогон едет вперёд (W) и проходит обе точки по прямой.</summary>
        private (Vector2 Pickup, Vector2 Drop)? DemoOrderPoints(PlayerCar car)
        {
            var f = car.ForwardXZ();
            var pu = car.Pos + f * 35f;
            var dr = car.Pos + f * 130f;
            _taxiPuY = _taxiAgent?.GroundAt?.Invoke(pu.X, pu.Y) ?? 0f;
            _taxiDrY = _taxiAgent?.GroundAt?.Invoke(dr.X, dr.Y) ?? 0f;
            return (pu, dr);
        }

        private float _taxiPuY, _taxiDrY;   // высоты точек заказа (узлы/рельеф)

        /// <summary>Луч-маркер точки заказа (жёлтый — пассажир, зелёный — адрес).</summary>
        private void ShowTaxiMark(Vector2 p, bool pickup)
        {
            if (_taxiMark == null)
            {
                _taxiMark = new MeshInstance3D
                {
                    Mesh = new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 14f },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = new Color(1f, 0.85f, 0.2f, 0.65f),
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = new Color(1f, 0.8f, 0.15f);
                m.EmissionEnergyMultiplier = 1.8f;
                _taxiMark.MaterialOverride = m;
                AddChild(_taxiMark);
            }
            float y = pickup ? _taxiPuY : _taxiDrY;
            _taxiMark.Position = new Vector3(p.X, y + 7f, p.Y);
            _taxiMark.Visible = true;
            var mat = _taxiMark.MaterialOverride as StandardMaterial3D;
            if (mat != null)
                mat.AlbedoColor = pickup
                    ? new Color(1f, 0.85f, 0.2f, 0.65f)
                    : new Color(0.3f, 1f, 0.45f, 0.65f);
        }

        private void HideTaxiMark()
        {
            if (_taxiMark != null) _taxiMark.Visible = false;
        }

        /// <summary>Ф17.17: шаг смены «водитель автобуса» (Main зовёт рядом
        /// с StepTaxiJob). Спавн автобуса у ближайшего терминала, расписание
        /// по пути линии (8 м/с + 10 с/остановку), двери [E], оценка
        /// «вовремя» ±(−30/+60 с), пассажиры платят 2 ₡ в выручку ОТ.</summary>
        public void StepBusJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_BUS_JOB") == "1";
            if (!job || agent?.Cam == null || _busLines.Count == 0) return;
            _busAgent = agent;
            float dt = (float)delta;

            if (!_busSpawned)
            {
                var pp0 = agent.Cam.PedPos;
                BusLine best = null;
                float bd = float.MaxValue;
                foreach (var line in _busLines)
                {
                    var p0 = SamplePath(line.Bus.Path, line.StopDists[0],
                        false, out _, 0f);
                    float d = new Vector2(p0.X, p0.Z)
                        .DistanceTo(new Vector2(pp0.X, pp0.Z));
                    if (d < bd) { bd = d; best = line; }
                }
                if (best == null) return;
                var ps = SamplePath(best.Bus.Path, best.StopDists[0],
                    false, out var fw, 0f);
                float yaw = MathF.Atan2(-fw.X, -fw.Z);
                agent.SpawnBus(new Vector2(ps.X, ps.Z),
                    yaw * 180f / Mathf.Pi);
                _busJobLine = best;
                _busSpawned = true;
            }

            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_BUS_DEMO") == "1";
            bool inBus = agent.InBus && agent.Bus != null;
            agent.BusAutoInput = demo && inBus && _busJobLine != null
                ? BusAutopilotInput : null;
            agent.BusNoCollide = demo;   // автопилот — как сим-автобусы (M0)

            if (!inBus && _busShift is { Active: true } shX)
            {
                float wage0 = BusShiftSim.EndShift(shX);
                EconomySim.PlayerWallet += wage0;
                GD.Print($"[bus-metrics] смена закрыта (выход из ТС): " +
                         $"остановок {shX.Served}/{shX.Stops.Count}, вовремя " +
                         $"{shX.PunctualCount}, пассажиров {shX.Boarded}, " +
                         $"зарплата {wage0:0.0} ₡ (база 55 + 10×вовремя §8.2)");
                ShowToast($"Смена закрыта: +{wage0:0.0} ₡, остановок " +
                          $"{shX.Served}, вовремя {shX.PunctualCount}");
                ClearBusPax();
                _busHint = "";
            }
            if (!inBus) return;

            if (_busShift is not { Active: true })
            {
                var line = _busJobLine;
                // новая смена — только у терминала линии (иначе автобус
                // «стартует» издалека и автопилот уводит его за карту)
                var pT = SamplePath(line.Bus.Path, line.StopDists[0],
                    false, out _, 0f);
                if (new Vector2(pT.X, pT.Z)
                    .DistanceTo(new Vector2(agent.Bus.Pos.X, agent.Bus.Pos.Y)) > 60f)
                {
                    _busHint = "АВТОБУС · вернись на терминал линии для новой смены";
                    return;
                }
                var posArr = new Vector3[line.StopDists.Length];
                for (int i = 0; i < line.StopDists.Length; i++)
                    posArr[i] = SamplePath(line.Bus.Path, line.StopDists[i],
                        false, out _, 0f);
                _busShift = BusShiftSim.MakeShift(posArr, line.StopDists,
                    _hoursAbs);
                if (BusShiftSim.ServeStop(_busShift, 0, _hoursAbs))
                    _busShift.NextStopIdx = 1;   // терминал отправления — сразу
                _busProjMax = 0;
                ShowToast("Смена автобусника: веди маршрут по расписанию, " +
                          "[E] — двери на остановке");
                GD.Print($"[bus] смена начата: остановок {_busShift.Stops.Count}, " +
                          $"отправление {_hoursAbs:F2} ч, план концевой " +
                          $"{_busShift.Stops[^1].PlannedHours:F2} ч, " +
                          $"маршрут {line.Bus.Path.TotalLen:F0} м");
            }

            var sh = _busShift;
            var busPos = agent.Bus.Pos;
            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_busEPrev;
            _busEPrev = eKey;
            if (demo) ePress = false;

            if (sh.DoorsOpen)
            {
                sh.DoorsTimer -= dt;
                _busDoorBoardTimer -= dt;
                if (_busDoorBoardTimer <= 0 && sh.Boarded < 12)
                {
                    _busDoorBoardTimer = 3.0;
                    var (nb, fare) = BusShiftSim.BoardOne(sh);
                    if (nb > 0)
                    {
                        TransitSim.BoardedTotal += nb;
                        TransitSim.FaresPaid += nb;
                        TransitSim.FareRevenue += fare;
                    }
                }
                if (sh.DoorsTimer <= 0)
                {
                    sh.DoorsOpen = false;
                    var st = sh.Stops[sh.NextStopIdx];
                    double late = (st.ActualHours - st.PlannedHours) * 3600.0;
                    ShowToast(st.Punctual
                        ? $"Остановка {sh.NextStopIdx + 1}/{sh.Stops.Count}: " +
                          $"вовремя (+{late:F0} c)"
                        : $"Остановка {sh.NextStopIdx + 1}/{sh.Stops.Count}: " +
                          $"опоздал (+{late:F0} c)");
                    sh.NextStopIdx++;
                    if (sh.NextStopIdx >= sh.Stops.Count)
                    {
                        float wage = BusShiftSim.EndShift(sh);
                        EconomySim.PlayerWallet += wage;
                        GD.Print($"[bus-metrics] смена закрыта: остановок " +
                                 $"{sh.Served}/{sh.Stops.Count}, вовремя " +
                                 $"{sh.PunctualCount}, пассажиров {sh.Boarded}, " +
                                 $"зарплата {wage:0.0} ₡ (база 55 + " +
                                 $"10×вовремя §8.2)");
                        ShowToast($"Маршрут пройден! Зарплата " +
                                  $"+{wage:0.0} ₡ (вовремя " +
                                  $"{sh.PunctualCount}/{sh.Stops.Count})");
                        // демо-смена завершена: выходим из автобуса —
                        // автопилот гаснет, лог CI чистый
                        if (demo && _busAgent != null && _busAgent.InBus)
                            _busAgent.ToggleBus();
                        ClearBusPax();
                        _busHint = "";
                    }
                }
            }
            else if (sh.NextStopIdx < sh.Stops.Count)
            {
                var sp = sh.Stops[sh.NextStopIdx];
                float dStop = new Vector2(sp.Pos.X, sp.Pos.Z)
                    .DistanceTo(busPos);
                // рано — двери по расписанию (окно −30 с); открыть раньше —
                // остановка не «вовремя» (расписание §9.1). Скорость
                // докатывания 2.5 м/с (9 км/ч): при крупном dt headless
                // ползание скачет 1.4-2.3 м/с, порог 0.6 проскакивался
                if (dStop < 16f && MathF.Abs(agent.Bus.Speed) < 2.5f &&
                    _hoursAbs >= sp.PlannedHours - BusShiftSim.EarlyToleranceHours &&
                    (ePress || demo))
                {
                    BusShiftSim.ServeStop(sh, sh.NextStopIdx, _hoursAbs);
                    sh.DoorsOpen = true;
                    sh.DoorsTimer = BusShiftSim.DwellSec;
                    _busDoorBoardTimer = 1.5;
                }
            }

            // HUD смены
            StepBusPax(agent, sh);   // Ф17.19: вошедшие пассажиры видны в салоне
            string head;
            if (sh.NextStopIdx < sh.Stops.Count)
            {
                var sp2 = sh.Stops[sh.NextStopIdx];
                float dStop = new Vector2(sp2.Pos.X, sp2.Pos.Z)
                    .DistanceTo(busPos);
                double dev = (_hoursAbs - sp2.PlannedHours) * 3600.0;
                string devS = (dev >= 0 ? "+" : "−") + $"{Math.Abs(dev):F0} c";
                bool atStop = dStop < 16f && MathF.Abs(agent.Bus.Speed) < 2.5f;
                head = $"АВТОБУС · ост. {sh.NextStopIdx + 1}/{sh.Stops.Count} · " +
                       $"{dStop:F0} м · план {FmtClock(sp2.PlannedHours)} " +
                       $"{devS}" +
                       (atStop && _hoursAbs < sp2.PlannedHours - BusShiftSim.EarlyToleranceHours
                           ? " · рано — жди плана"
                           : atStop ? " · [E] двери" : "");
            }
            else head = "АВТОБУС · маршрут пройден";
            _busHint = head + (sh.DoorsOpen
                ? $" · стоянка {sh.DoorsTimer:F0} c, пассажиры {sh.Boarded}"
                : "");

            // метрики смены (GOR_BUS_METRICS=1, раз в 10 с)
            _busMetricTimer += dt;
            if (_busMetricTimer >= 10f)
            {
                _busMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_BUS_METRICS") == "1")
                {
                    float dNext = sh.NextStopIdx < sh.Stops.Count
                        ? new Vector2(sh.Stops[sh.NextStopIdx].Pos.X,
                              sh.Stops[sh.NextStopIdx].Pos.Z)
                            .DistanceTo(busPos)
                        : -1f;
                    GD.Print($"[bus-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"остановок {sh.Served}/{sh.Stops.Count}, вовремя " +
                             $"{sh.PunctualCount}, пассажиров {sh.Boarded}, " +
                             $"автобус ({busPos.X:F1},{busPos.Y:F1}) " +
                             $"v={agent.Bus.Speed:F1} м/с → ост.{sh.NextStopIdx + 1}: " +
                             $"{dNext:F0} м, кошелёк {EconomySim.PlayerWallet:0.0} ₡");
                }
            }
        }

        // Ф17.18 (v0.103, GDD §8.2): смена «курьер» — доставки по адресам
        // (пешком/ТС), [R] взять заказ, [E] забрать/доставить, [X] закрыть.
        private CourierShift _courierShift = new();
        private PlayerAgentNode _courierAgent;
        private int _courierOrderId;
        private uint _courierRng = 20261212u;
        private float _courierSpawnTimer;
        private double _courierMetricTimer;
        private bool _courierRPrev, _courierEPrev, _courierXPrev;
        private ParcelOrder _courierPendingOrder;
        private bool _courierPending, _courierStarted;
        private float _courierXCool;   // пауза старт/закрытие (одна рамка)
        private float _courierPuY, _courierDrY;   // высоты точек (узлы/рельеф)
        private string _courierHint = "";

        // Ф17.23 (v0.108, GDD §8.2/§6.6): смена «пожарный» — пожары города,
        // струя 25 м, гидрант ×1.5, оценка «потушено/ущерб», база 70 ₡
        private FireShift _fireShift = new();
        private PlayerAgentNode _fireAgent;
        private int _fireTaskId;
        private float _fireMetricTimer;
        private bool _fireRPrev, _fireEPrev, _fireXPrev, _fireStarted,
            _firePainted, _fireJet;
        private float _fireXCool;   // пауза старт/закрытие (одна рамка)
        private readonly List<Vector3> _fireHydrants = new();   // §6.6 (Result.FireHydrants)
        private readonly HashSet<int> _fireDone = new();   // инциденты, закрытые игроком
        private FireTask _firePending;   // предложенный диспетчером 01 выезд
        private MeshInstance3D _fireMark;
        private string _fireHint = "";

        // Ф17.24 (v0.109, GDD §8.2/§6.6): смена «медик» — выезды со скорой
        // на Medical-инциденты, помощь в 10 м / 20 с, «спасённые», база 65 ₡
        private MedShift _medShift = new();
        private PlayerAgentNode _medAgent;
        private int _medCallId;
        private float _medMetricTimer;
        private bool _medRPrev, _medEPrev, _medXPrev, _medStarted,
            _medPainted, _medAid;
        private float _medXCool;   // пауза старт/закрытие (одна рамка)
        private readonly HashSet<int> _medDone = new();   // инциденты, закрытые игроком
        private MedCall _medPending;   // предложенный диспетчером 103 вызов
        private MeshInstance3D _medMark;
        private string _medHint = "";

        // Ф17.25 (v0.110, GDD §8.2/§6.2): смена «полицейский» — патруль +
        // вызовы диспетчера 02 (Fight), задержание в 12 м / 15 с,
        // «задержания/штрафы», база 60 ₡
        private PoliceShift _polShift = new();
        private PlayerAgentNode _polAgent;
        private int _polCallId;
        private float _polMetricTimer;
        private bool _polRPrev, _polEPrev, _polXPrev, _polStarted,
            _polPainted, _polArrest;
        private float _polXCool;   // пауза старт/закрытие (одна рамка)
        private readonly HashSet<int> _polDone = new();   // инциденты, закрытые игроком
        private PoliceCall _polPending;   // предложенный диспетчером 02 вызов
        private MeshInstance3D _polMark;
        private string _polHint = "";

        // Ф17.26 (v0.111, GDD §8.2/§8.1): смена «продавец» — витрина,
        // покупатели-педы у кассы, «касса за смену», база 30 ₡
        private ShopShift _shopShift = new();
        private PlayerAgentNode _shopAgent;
        private int _shopCustId;
        private float _shopMetricTimer, _shopSpawnT;
        private bool _shopXPrev, _shopEPrev, _shopStarted, _shopServeOn;
        private float _shopXCool;
        private Vector3 _shopCounter;
        private Vector2 _shopFace = new(1f, 0f);   // направление очереди
        private MeshInstance3D _shopMark;
        private string _shopHint = "";
        private readonly List<ShopPed> _shopPeds = new();

        /// <summary>Покупатель смены продавца: пед + очередь (§4.5).</summary>
        private sealed class ShopPed
        {
            public ShopCustomer C;
            public MeshInstance3D Vis;
            public Vector3 Pos, Target;
            public bool Queued, Serving;
        }

        // Ф17.27-28 (v0.112–v0.113, GDD §6.2): ЛИЧНЫЙ розыск игрока (0–6 звёзд)
        private PlayerWanted _wanted = new();
        private PlayerAgentNode _wantedAgent;
        private int _wantedCarEnters;
        private float _wantedMetricTimer, _wantedShoutT, _wantedRetryT;
        private float _wanFine, _wanShoutedAt = -1f;
        private float _wanDemoT, _wanDemoQuitT, _wanDemoNextT;
        private int _wanDemoPhase, _wanDemoOffs;
        private bool _wanEPrev, _wantedShouted;
        private readonly List<Vector3> _wantedPatrols = new();
        private readonly List<MeshInstance3D> _wantedPatrolMarks = new();
        private readonly List<MeshInstance3D> _wantedSwatMarks = new();
        private readonly List<Vector3> _wantedPosts = new();
        private readonly List<MeshInstance3D> _wantedPostMarks = new();
        private int _wantedPatrolStars = -1, _wantedPoliceN;
        private float _wantedHoursSkip, _wanSkipTotal;
        private Vector3 _wantedHome;
        private bool _wantedHomeSet;
        private float _wanCrashCd, _wanSleepTotal;
        private Vector2 _wanPrevPedPos;
        private float _wanPedSpeed, _wanHitCd;
        private CanvasLayer _wantedLayer;
        private Label _wantedLabel;
        private string _wantedHint = "";

        /// <summary>Ф17.18: шаг смены курьера (Main зовёт рядом с
        /// StepBusJob). Смена стартует сразу (пешком/ТС §8.2), закрывается
        /// [X]; заказы на телефон, забор посылки и доставка у адреса [E]
        /// (8 м пешком, 12 м в ТС).</summary>
        public void StepCourierJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_COURIER_JOB") == "1";
            if (!job || agent?.Cam == null) return;
            _courierAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_COURIER_DEMO") == "1";

            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_courierEPrev;
            _courierEPrev = eKey;
            bool rKey = Input.IsKeyPressed(Key.R);
            bool rPress = rKey && !_courierRPrev;
            _courierRPrev = rKey;
            bool xKey = Input.IsKeyPressed(Key.X);
            bool xPress = xKey && !_courierXPrev;
            _courierXPrev = xKey;
            if (demo) ePress = rPress = xPress = false;   // демо: без клавиш
            _courierXCool -= dt;

            var sh = _courierShift;
            bool inCar = agent.InCar && agent.Car != null;
            Vector2 pos = inCar
                ? agent.Car.Pos
                : new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);
            float radius = inCar ? 12f : 8f;   // как посадка такси/пешеход

            // закрытие смены: [X], в демо — автоматически после 3 доставок
            // (до старта — одна рамка не должна и закрыть, и открыть сразу)
            if (sh.Active && (xPress || (demo && sh.Delivered >= 3)))
            {
                float pay = CourierShiftSim.EndShift(sh);
                EconomySim.PlayerWallet += pay;
                float total = pay + sh.PaySum + sh.BonusSum;
                ShowToast($"Смена закрыта: итого +{total:0.0} ₡, " +
                          $"доставок {sh.Delivered}");
                GD.Print($"[courier-metrics] смена закрыта: заказов " +
                         $"{sh.Issued}, доставок {sh.Delivered}, просрочено " +
                         $"{sh.Expired}, в срок {sh.OnTime}/" +
                         $"{Math.Max(sh.Delivered, 1)}, опозданий {sh.Late}, " +
                         $"оплаты {sh.PaySum:0.0} ₡, бонусы " +
                         $"{sh.BonusSum:0.0} ₡, база {pay:0} ₡, " +
                         $"итого +{total:0.0} ₡");
                // демо-смена завершена: выходим из ТС — лог CI чистый
                if (demo && _courierAgent != null && _courierAgent.InCar)
                    _courierAgent.ToggleCar();
                _courierHint = "";
                _courierPending = false;
                _courierPendingOrder = null;
                HideTaxiMark();
                _courierXCool = 0.6f;   // одна рамка — одно действие по [X]
                return;
            }

            // старт: автоматически один раз; повторная смена — снова [X]
            if (!sh.Active && (!_courierStarted ||
                               (xPress && _courierXCool <= 0f)))
            {
                _courierShift = new CourierShift
                { Active = true, StartHours = _hoursAbs };
                _courierStarted = true;
                ShowToast("Смена курьера: доставки по адресам — [R] взять заказ");
                GD.Print("[courier] смена начата (GOR_COURIER_JOB=1, " +
                         "посылка 4 ₡ + 1 ₡/км, база 35 ₡ §8.2)");
            }
            sh = _courierShift;
            if (!sh.Active) return;

            if (demo && !agent.InCar)
            {
                _courierHint = "";   // демо: заказы ждут ТС
                return;
            }

            if (CourierShiftSim.ExpireStale(sh, _hoursAbs) > 0)
                ShowToast("Посылку не забрали вовремя — заказ ушёл");

            // спавнер заказов: свободен — через паузу новый (демо — сразу)
            if (sh.Current == null)
            {
                _courierSpawnTimer += dt;
                float gap = demo ? 0.8f : 6f;
                if (_courierSpawnTimer >= gap &&
                    PedNet is { Nodes.Count: > 8 })
                {
                    _courierSpawnTimer = 0f;
                    var pts = demo
                        ? DemoCourierPoints(agent.Car)
                        : PickCourierPoints(pos);
                    if (pts.HasValue)
                    {
                        var o = CourierShiftSim.MakeOrder(++_courierOrderId,
                            pts.Value.Pickup, pts.Value.Drop, _hoursAbs);
                        sh.Issued++;
                        if (demo) CourierShiftSim.Accept(sh, o, _hoursAbs);
                        _courierPendingOrder = demo ? null : o;
                        _courierPending = _courierPendingOrder != null;
                    }
                }
            }

            // телефон: взять заказ [R] (v1: одна активная посылка)
            string phoneLine = _courierPending && _courierPendingOrder != null &&
                sh.Current == null
                ? $"[R] ВЗЯТЬ ЗАКАЗ №{_courierPendingOrder.Id} · " +
                  $"{_courierPendingOrder.DistanceM / 1000f:F1} км · " +
                  $"{_courierPendingOrder.Pay:0.0} ₡"
                : "";
            if (_courierPending && _courierPendingOrder != null &&
                sh.Current == null && rPress &&
                CourierShiftSim.Accept(sh, _courierPendingOrder, _hoursAbs))
            {
                _courierPending = false;
                _courierPendingOrder = null;
                ShowToast($"Заказ №{sh.Current.Id} принят — к отправителю");
            }

            // фазы посылки: к отправителю / несём к адресу; HUD — две строки
            string courierLine = "";
            if (sh.Current is { } cur)
            {
                float dPu = pos.DistanceTo(cur.Pickup);
                float dDr = pos.DistanceTo(cur.Drop);
                if (cur.State == ParcelState.ToPickup && dPu < radius &&
                    (ePress || demo))
                {
                    CourierShiftSim.TakeParcel(sh);
                    ShowToast($"Посылка №{cur.Id} у курьера — " +
                              $"к адресу {dDr:F0} м");
                }
                else if (cur.State == ParcelState.Carrying && dDr < radius &&
                         (ePress || demo))
                {
                    var (p, bonus, onTime) =
                        CourierShiftSim.Deliver(sh, _hoursAbs);
                    EconomySim.PlayerWallet += p + bonus;
                    ShowToast(onTime
                        ? $"Заказ №{cur.Id}: +{p:0.0} ₡ +бонус {bonus:0.0} ₡ (в срок)"
                        : $"Заказ №{cur.Id}: +{p:0.0} ₡ (опоздал)");
                }

                courierLine = cur.State == ParcelState.ToPickup
                    ? $"КУРЬЕР №{cur.Id} · {cur.Pay:0.0} ₡ · отправитель {dPu:F0} м" +
                      (dPu < radius ? " [E] забрать" : "")
                    : $"КУРЬЕР №{cur.Id} · {cur.Pay:0.0} ₡ · адрес {dDr:F0} м" +
                      (dDr < radius ? " [E] доставить" : "");
                ShowTaxiMark(cur.State == ParcelState.ToPickup
                    ? cur.Pickup : cur.Drop,
                    cur.State == ParcelState.ToPickup);
            }
            else HideTaxiMark();
            _courierHint = courierLine.Length > 0
                ? (phoneLine.Length > 0 ? courierLine + "\n" + phoneLine : courierLine)
                : phoneLine;

            // метрики смены (GOR_COURIER_METRICS=1, раз в 10 с)
            _courierMetricTimer += dt;
            if (_courierMetricTimer >= 10f)
            {
                _courierMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_COURIER_METRICS") == "1")
                    GD.Print($"[courier-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"заказов {sh.Issued}, принят/доставлено " +
                             $"{sh.Accepted}/{sh.Delivered}, просрочено " +
                             $"{sh.Expired}, в срок {sh.OnTime}, опозданий " +
                             $"{sh.Late}, оплаты {sh.PaySum:0.0} ₡, бонусы " +
                             $"{sh.BonusSum:0.0} ₡, кошелёк " +
                             $"{EconomySim.PlayerWallet:0.0} ₡");
            }
        }

        /// <summary>Точка заказа курьера у узлов пешеходной сети: отправитель —
        /// узел в 40–400 м (пешком дойти), адрес — другой узел в 250–600 м от
        /// него (окно «в срок» идёт в игровых часах §11.3, урок Ф17.17).</summary>
        private (Vector2 Pickup, Vector2 Drop)? PickCourierPoints(Vector2 cur)
        {
            for (int a = 0; a < 12; a++)
            {
                _courierRng = _courierRng * 1664525u + 1013904223u;
                int ri = (int)((_courierRng >> 8) % (uint)_residents.Count);
                var r = _residents[ri];
                int pn = r.HomeNode >= 0 ? r.HomeNode : r.StopNode;
                if (pn < 0) continue;
                var pu = PedNet.Nodes[pn];
                var pu2 = new Vector2(pu.X, pu.Z);
                float dCur = pu2.DistanceTo(cur);
                if (dCur < 40f || dCur > 400f) continue;
                _courierPuY = pu.Y;
                for (int b = 0; b < 12; b++)
                {
                    _courierRng = _courierRng * 1664525u + 1013904223u;
                    int di = (int)((_courierRng >> 8) % (uint)_residents.Count);
                    var r2 = _residents[di];
                    int dn = r2.HomeNode >= 0 ? r2.HomeNode : r2.StopNode;
                    if (dn < 0) continue;
                    var dr = PedNet.Nodes[dn];
                    var dr2 = new Vector2(dr.X, dr.Z);
                    float dLeg = pu2.DistanceTo(dr2);
                    if (dLeg < 250f || dLeg > 600f) continue;
                    _courierDrY = dr.Y;
                    return (pu2, dr2);
                }
            }
            return null;
        }

        /// <summary>Демо-приёмка: отправитель и адрес по курсу ТС —
        /// автопрогон едет вперёд (W) и проходит обе точки по прямой.</summary>
        private (Vector2 Pickup, Vector2 Drop)? DemoCourierPoints(PlayerCar car)
        {
            var f = car.ForwardXZ();
            var pu = car.Pos + f * 25f;
            var dr = car.Pos + f * 90f;
            _courierPuY = _courierAgent?.GroundAt?.Invoke(pu.X, pu.Y) ?? 0f;
            _courierDrY = _courierAgent?.GroundAt?.Invoke(dr.X, dr.Y) ?? 0f;
            return (pu, dr);
        }

        // ------------------------------------------------------------------
        // Ф17.23 (v0.108, GDD §8.2/§6.6): смена «пожарный» — «смена на
        // части: пожары города». Старт [X] (как курьер), диспетчер 01
        // отдаёт ближайший активный пожар города, [R] принять выезд,
        // [E] струя on/off (25 м, гидрант < 60 м — ×1.5 §6.6); NPC-экипаж
        // потушил первым — «ущерб» (Missed). Красное ТС + мигалка (§5.8).
        // ------------------------------------------------------------------

        /// <summary>Шаг смены «пожарный» (Main зовёт рядом с
        /// StepCourierJob). Демо GOR_FIRE_DEMO=1 — автостарт, пожары по
        /// курсу ТС (гидрант 30 м), авто-струя, автозакрытие после 3.</summary>
        public void StepFireJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_FIRE_JOB") == "1";
            if (!job || agent?.Cam == null) return;
            _fireAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_FIRE_DEMO") == "1";

            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_fireEPrev;
            _fireEPrev = eKey;
            bool rKey = Input.IsKeyPressed(Key.R);
            bool rPress = rKey && !_fireRPrev;
            _fireRPrev = rKey;
            bool xKey = Input.IsKeyPressed(Key.X);
            bool xPress = xKey && !_fireXPrev;
            _fireXPrev = xKey;
            if (demo) ePress = rPress = xPress = false;   // демо: без клавиш
            _fireXCool -= dt;

            var sh = _fireShift;
            bool inCar = agent.InCar && agent.Car != null;
            Vector2 pos = inCar
                ? agent.Car.Pos
                : new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);

            // закрытие смены: [X], в демо — после 3 потушенных
            // (автовыход из ТС, как в демо курьера)
            if (sh.Active && (xPress || (demo && sh.Extinguished >= 3)))
            {
                float pay = FireShiftSim.EndShift(sh);
                EconomySim.PlayerWallet += pay;
                float total = pay + sh.PaySum + sh.BonusSum;
                ShowToast($"Смена закрыта: итого +{total:0.0} ₡, " +
                          $"пожаров {sh.Extinguished}, ущерб {sh.Missed}");
                GD.Print($"[fire-metrics] смена закрыта: пожаров {sh.Issued}, " +
                         $"потушено {sh.Extinguished} (быстро {sh.Fast}), " +
                         $"ущерб — тушили чужие {sh.Missed}, оплаты " +
                         $"{sh.PaySum:0.0} ₡, бонусы {sh.BonusSum:0.0} ₡, " +
                         $"база {pay:0} ₡ (§8.2), итого +{total:0.0} ₡");
                if (demo)
                {
                    if (_fireAgent != null && _fireAgent.InCar)
                        _fireAgent.ToggleCar();   // выход из ТС — лог CI чистый
                    _fireAgent.FireDemoQuit = true;
                }
                _fireJet = false;
                _firePending = null;
                HideFireMark();
                _fireHint = "";
                _fireXCool = 0.6f;   // одна рамка — одно действие по [X]
                return;
            }

            // старт: автоматически один раз; повторная смена — снова [X]
            if (!sh.Active && (!_fireStarted || (xPress && _fireXCool <= 0f)))
            {
                _fireShift = new FireShift
                { Active = true, StartHours = _hoursAbs };
                _fireStarted = true;
                ShowToast("Смена пожарного: диспетчер 01 отдаёт пожары — [R] выезд");
                GD.Print("[fire] смена начата (GOR_FIRE_JOB=1, пожар 15 ₡ " +
                         "+ бонус «быстро» 25 %, база 70 ₡ §8.2)");
            }
            sh = _fireShift;
            if (!sh.Active) return;

            if (inCar && !_firePainted)
            {
                agent.PaintFire();   // §5.8: красный кузов + мигалка
                _firePainted = true;
            }

            // гонка с NPC-экипажами: наш пожар тушили чужие — «ущерб»
            if (sh.Current is { IncidentId: >= 0 } curGone)
            {
                var incGone = FindIncident(curGone.IncidentId);
                if (incGone == null || incGone.Resolved)
                {
                    FireShiftSim.ForfeitNpc(sh);
                    _fireDone.Add(curGone.IncidentId);
                    ShowToast($"Пожар №{curGone.Id} потушен чужим экипажем — ущерб");
                }
            }

            float dCur = sh.Current != null
                ? pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z))
                : float.MaxValue;

            // демо-приёмка: пожары по курсу ТС (гидрант в 30 м — «быстро»),
            // автоприём без клавиш
            if (demo && sh.Current == null && inCar)
            {
                var t = FireShiftSim.MakeTask(++_fireTaskId,
                    DemoFirePoints(agent.Car), _hoursAbs, 30f);
                FireShiftSim.Accept(sh, t);
                ShowToast($"Выезд №{t.Id}: диспетчер 01 — пожар впереди");
            }

            // диспетчер 01: держим один предложенный выезд до решения игрока
            if (!demo && sh.Current == null)
            {
                if (_firePending != null)
                {
                    var pin = _firePending.IncidentId >= 0
                        ? FindIncident(_firePending.IncidentId) : null;
                    if (pin == null || pin.Resolved)
                    {
                        // предложение умерло до приёма — ждать следующего
                        _firePending = null;
                    }
                }
                if (_firePending == null)
                {
                    float bd = float.MaxValue;
                    EmsSim.Incident best = null;
                    foreach (var inc in _emsIncidents)
                    {
                        if (inc.Kind != EmsSim.IncKind.Fire || inc.Resolved ||
                            _fireDone.Contains(inc.Id)) continue;
                        float d = new Vector2(inc.Pos.X, inc.Pos.Z)
                            .DistanceTo(pos);
                        if (d < bd) { bd = d; best = inc; }
                    }
                    if (best != null)
                        _firePending = FireShiftSim.MakeTask(++_fireTaskId,
                            best.Pos, _hoursAbs, HydrantDistAt(best.Pos),
                            best.Id);
                }
            }

            // телефон диспетчера 01: принять выезд [R]
            string phoneLine = _firePending != null && sh.Current == null
                ? $"[R] ВЫЕЗД №{_firePending.Id} · пожар " +
                  $"{pos.DistanceTo(new Vector2(_firePending.Pos.X, _firePending.Pos.Z)):F0} м" +
                  (_firePending.HydrantDist < FireShiftSim.HydrantNear
                      ? " · гидрант рядом ×1.5"
                      : "")
                : "";
            if (_firePending != null && sh.Current == null && rPress &&
                FireShiftSim.Accept(sh, _firePending))
            {
                ShowToast($"Выезд №{sh.Current.Id} принят — к пожару " +
                          $"{pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z)):F0} м");
                _firePending = null;
            }

            // струя: [E] — вкл/выкл в радиусе 25 м; демо — авто при подходе
            string fireLine = "";
            if (sh.Current is { } cur)
            {
                float dFire = pos.DistanceTo(
                    new Vector2(cur.Pos.X, cur.Pos.Z));
                bool inRange = dFire <= FireShiftSim.JetRange;
                if (ePress && inRange) _fireJet = !_fireJet;
                if (demo && inRange) _fireJet = true;
                if (FireShiftSim.StepJet(sh, dt, _fireJet ? dFire : 999f))
                {
                    var (pay, bonus, fast) = FireShiftSim.Extinguish(sh);
                    EconomySim.PlayerWallet += pay + bonus;
                    if (cur.IncidentId >= 0)
                    {
                        _fireDone.Add(cur.IncidentId);
                        var inc = FindIncident(cur.IncidentId);
                        if (inc != null) inc.Resolved = true;   // экипажи свободны
                    }
                    ShowToast($"Пожар №{cur.Id} потушен: +{pay:0.0} ₡" +
                              (fast ? $" +бонус {bonus:0.0} ₡ (быстро)" : ""));
                    _fireJet = false;
                    HideFireMark();
                }
                else
                {
                    ShowFireMark(cur.Pos);
                    float pct = Math.Clamp(
                        sh.StreamT / FireShiftSim.ExtinguishSec * 100f, 0f, 99f);
                    fireLine = _fireJet && inRange
                        ? $"ПОЖАРНЫЙ №{cur.Id} · струя {pct:F0} %" +
                          (cur.HydrantDist < FireShiftSim.HydrantNear
                              ? " · гидрант ×1.5" : "")
                        : $"ПОЖАРНЫЙ №{cur.Id} · пожар {dFire:F0} м" +
                          (inRange ? " [E] струя"
                              : " — подъехать ближе (25 м)");
                }
            }
            else HideFireMark();
            _fireHint = fireLine.Length > 0
                ? (phoneLine.Length > 0 ? fireLine + "\n" + phoneLine : fireLine)
                : phoneLine;

            // демо: газ к пожару / тормоз у точки струи (ведёт PlayerAgent)
            agent.FireDemoDrive = demo && inCar &&
                (sh.Current == null || dCur > 20f);
            agent.FireDemoBrake = demo && inCar && sh.Current != null &&
                dCur <= 20f && MathF.Abs(agent.Car.Speed) > 0.3f;

            // метрики смены (GOR_FIRE_METRICS=1, раз в 10 с)
            _fireMetricTimer += dt;
            if (_fireMetricTimer >= 10f)
            {
                _fireMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_FIRE_METRICS") == "1")
                    GD.Print($"[fire-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"пожаров {sh.Issued}, потушено {sh.Extinguished} " +
                             $"(быстро {sh.Fast}), ущерб {sh.Missed}, гидрантов " +
                             $"в городе {_fireHydrants.Count}, кошелёк " +
                             $"{EconomySim.PlayerWallet:0.0} ₡");
            }
        }

        /// <summary>Инцидент по Id (гонка «игрок против NPC-экипажей»).</summary>
        private EmsSim.Incident FindIncident(int id)
        {
            foreach (var i in _emsIncidents)
                if (i.Id == id) return i;
            return null;
        }

        /// <summary>Расстояние до ближайшего гидранта (§6.6: < 60 м —
        /// струя ×1.5); без гидрантов рядом — 999 (без бонуса).</summary>
        private float HydrantDistAt(Vector3 p)
        {
            float bd = 999f;
            Vector2 p2 = new(p.X, p.Z);
            foreach (var h in _fireHydrants)
            {
                float d = new Vector2(h.X, h.Z).DistanceTo(p2);
                if (d < bd) bd = d;
            }
            return bd;
        }

        /// <summary>Демо-приёмка: пожар по курсу ТС — автопрогон доезжает
        /// по прямой и тушит струёй (гидрант условно в 30 м).</summary>
        private Vector3 DemoFirePoints(PlayerCar car)
        {
            var f = car.ForwardXZ();
            var p2 = car.Pos + f * 32f;
            float gy = _fireAgent?.GroundAt?.Invoke(p2.X, p2.Y) ?? 0f;
            return new Vector3(p2.X, gy, p2.Y);
        }

        /// <summary>Луч-маркер пожара (красный — диспетчер 01).</summary>
        private void ShowFireMark(Vector3 p)
        {
            if (_fireMark == null)
            {
                _fireMark = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 14f },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = new Color(1f, 0.25f, 0.2f, 0.65f),
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = new Color(1f, 0.2f, 0.15f);
                m.EmissionEnergyMultiplier = 1.8f;
                _fireMark.MaterialOverride = m;
                AddChild(_fireMark);
            }
            _fireMark.Position = new Vector3(p.X, p.Y + 7f, p.Z);
            _fireMark.Visible = true;
        }

        private void HideFireMark()
        {
            if (_fireMark != null) _fireMark.Visible = false;
        }

        // ------------------------------------------------------------------
        // Ф17.24 (v0.109, GDD §8.2/§6.6): смена «медик» — «выезды со скорой».
        // Старт [X] (как пожарный), диспетчер 103 отдаёт ближайший Medical-
        // инцидент города, [R] принять выезд, [E] помощь on/off (10 м, 20 с);
        // NPC-скорая увезла первой — Lost (не спасён). Белое ТС + синяя
        // мигалка (§5.8).
        // ------------------------------------------------------------------

        /// <summary>Шаг смены «медик» (Main зовёт рядом с StepFireJob).
        /// Демо GOR_MED_DEMO=1 — автостарт, вызовы по курсу ТС, авто-помощь,
        /// автозакрытие после 3 спасённых.</summary>
        public void StepMedJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_MED_JOB") == "1";
            if (!job || agent?.Cam == null) return;
            _medAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_MED_DEMO") == "1";

            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_medEPrev;
            _medEPrev = eKey;
            bool rKey = Input.IsKeyPressed(Key.R);
            bool rPress = rKey && !_medRPrev;
            _medRPrev = rKey;
            bool xKey = Input.IsKeyPressed(Key.X);
            bool xPress = xKey && !_medXPrev;
            _medXPrev = xKey;
            if (demo) ePress = rPress = xPress = false;   // демо: без клавиш
            _medXCool -= dt;

            var sh = _medShift;
            bool inCar = agent.InCar && agent.Car != null;
            Vector2 pos = inCar
                ? agent.Car.Pos
                : new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);

            // закрытие смены: [X], в демо — после 3 спасённых
            // (автовыход из ТС, как в демо пожарного)
            if (sh.Active && (xPress || (demo && sh.Saved >= 3)))
            {
                float pay = MedShiftSim.EndShift(sh);
                EconomySim.PlayerWallet += pay;
                float total = pay + sh.PaySum + sh.BonusSum;
                ShowToast($"Смена закрыта: итого +{total:0.0} ₡, " +
                          $"спасено {sh.Saved}, упущено {sh.Lost}");
                GD.Print($"[med-metrics] смена закрыта: вызовов {sh.Issued}, " +
                         $"спасено {sh.Saved} (скоро {sh.Fast}), " +
                         $"увезли чужие {sh.Lost}, оплаты " +
                         $"{sh.PaySum:0.0} ₡, бонусы {sh.BonusSum:0.0} ₡, " +
                         $"база {pay:0} ₡ (§8.2), итого +{total:0.0} ₡");
                if (demo)
                {
                    if (_medAgent != null && _medAgent.InCar)
                        _medAgent.ToggleCar();   // выход из ТС — лог CI чистый
                    _medAgent.MedDemoQuit = true;
                }
                _medAid = false;
                _medPending = null;
                HideMedMark();
                _medHint = "";
                _medXCool = 0.6f;   // одна рамка — одно действие по [X]
                return;
            }

            // старт: автоматически один раз; повторная смена — снова [X]
            if (!sh.Active && (!_medStarted || (xPress && _medXCool <= 0f)))
            {
                _medShift = new MedShift
                { Active = true, StartHours = _hoursAbs };
                _medStarted = true;
                ShowToast("Смена медика: диспетчер 103 отдаёт вызовы — [R] выезд");
                GD.Print("[med] смена начата (GOR_MED_JOB=1, выезд 15 ₡ " +
                         "+ бонус «скоро» 25 %, база 65 ₡ §8.2)");
            }
            sh = _medShift;
            if (!sh.Active) return;

            if (inCar && !_medPainted)
            {
                agent.PaintMed();   // §5.8: белый кузов + синяя мигалка
                _medPainted = true;
            }

            // гонка с NPC-скорыми: нашего пациента увезли чужие → Lost
            if (sh.Current is { IncidentId: >= 0 } curGone)
            {
                var incGone = FindIncident(curGone.IncidentId);
                if (incGone == null || incGone.Resolved)
                {
                    MedShiftSim.ForfeitNpc(sh);
                    _medDone.Add(curGone.IncidentId);
                    ShowToast($"Вызов №{curGone.Id} увезли чужие — не спасён");
                }
            }

            float dCur = sh.Current != null
                ? pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z))
                : float.MaxValue;

            // демо-приёмка: вызовы по курсу ТС (пациент в 28 м), автоприём
            if (demo && sh.Current == null && inCar)
            {
                var c = MedShiftSim.MakeCall(++_medCallId,
                    DemoMedPoints(agent.Car), _hoursAbs);
                MedShiftSim.Accept(sh, c);
                ShowToast($"Выезд №{c.Id}: диспетчер 103 — пациент впереди");
            }

            // диспетчер 103: держим один предложенный вызов до решения игрока
            if (!demo && sh.Current == null)
            {
                if (_medPending != null)
                {
                    var pin = _medPending.IncidentId >= 0
                        ? FindIncident(_medPending.IncidentId) : null;
                    if (pin == null || pin.Resolved)
                    {
                        // предложение умерло до приёма — ждать следующего
                        _medPending = null;
                    }
                }
                if (_medPending == null)
                {
                    float bd = float.MaxValue;
                    EmsSim.Incident best = null;
                    foreach (var inc in _emsIncidents)
                    {
                        if (inc.Kind != EmsSim.IncKind.Medical || inc.Resolved ||
                            _medDone.Contains(inc.Id)) continue;
                        float d = new Vector2(inc.Pos.X, inc.Pos.Z)
                            .DistanceTo(pos);
                        if (d < bd) { bd = d; best = inc; }
                    }
                    if (best != null)
                        _medPending = MedShiftSim.MakeCall(++_medCallId,
                            best.Pos, _hoursAbs, best.Id);
                }
            }

            // телефон диспетчера 103: принять выезд [R]
            string phoneLine = _medPending != null && sh.Current == null
                ? $"[R] ВЫЕЗД №{_medPending.Id} · пациент " +
                  $"{pos.DistanceTo(new Vector2(_medPending.Pos.X, _medPending.Pos.Z)):F0} м"
                : "";
            if (_medPending != null && sh.Current == null && rPress &&
                MedShiftSim.Accept(sh, _medPending))
            {
                ShowToast($"Выезд №{sh.Current.Id} принят — к пациенту " +
                          $"{pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z)):F0} м");
                _medPending = null;
            }

            // помощь: [E] — вкл/выкл в радиусе 10 м; демо — авто при подходе
            string medLine = "";
            if (sh.Current is { } cur)
            {
                float dPat = pos.DistanceTo(
                    new Vector2(cur.Pos.X, cur.Pos.Z));
                bool inRange = dPat <= MedShiftSim.AidRange;
                if (ePress && inRange) _medAid = !_medAid;
                if (demo && inRange) _medAid = true;
                if (MedShiftSim.StepAid(sh, dt, _medAid ? dPat : 999f))
                {
                    var (pay, bonus, fast) = MedShiftSim.Stabilize(sh);
                    EconomySim.PlayerWallet += pay + bonus;
                    if (cur.IncidentId >= 0)
                    {
                        _medDone.Add(cur.IncidentId);
                        var inc = FindIncident(cur.IncidentId);
                        if (inc != null) inc.Resolved = true;   // скорая свободна
                    }
                    ShowToast($"Пациент №{cur.Id} спасён: +{pay:0.0} ₡" +
                              (fast ? $" +бонус {bonus:0.0} ₡ (скоро)" : ""));
                    _medAid = false;
                    HideMedMark();
                }
                else
                {
                    ShowMedMark(cur.Pos);
                    float pct = Math.Clamp(
                        sh.AidT / MedShiftSim.AidSec * 100f, 0f, 99f);
                    medLine = _medAid && inRange
                        ? $"МЕДИК №{cur.Id} · помощь {pct:F0} %"
                        : $"МЕДИК №{cur.Id} · пациент {dPat:F0} м" +
                          (inRange ? " [E] помощь"
                              : " — подъехать ближе (10 м)");
                }
            }
            else HideMedMark();
            _medHint = medLine.Length > 0
                ? (phoneLine.Length > 0 ? medLine + "\n" + phoneLine : medLine)
                : phoneLine;

            // демо: газ к пациенту / тормоз у точки помощи (ведёт PlayerAgent);
            // страховка: пациент вне досягаемости (перелетели на скорости
            // или встали в затор/недотормозили) — переносим вызов на 8 м
            // по курсу ТС (демо-точки синтетические, живая игра не трогается)
            if (demo && sh.Current is { IncidentId: < 0 } &&
                dCur > MedShiftSim.AidRange + 1f &&
                (dCur > 50f || MathF.Abs(agent.Car.Speed) < 0.6f))
                sh.Current.Pos = DemoMedPoints(agent.Car);
            agent.MedDemoDrive = demo && inCar &&
                (sh.Current == null || dCur > 8f);
            agent.MedDemoBrake = demo && inCar && sh.Current != null &&
                dCur <= 8f && MathF.Abs(agent.Car.Speed) > 0.3f;

            // метрики смены (GOR_MED_METRICS=1, раз в 10 с)
            _medMetricTimer += dt;
            if (_medMetricTimer >= 10f)
            {
                _medMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_MED_METRICS") == "1")
                    GD.Print($"[med-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"вызовов {sh.Issued}, спасено {sh.Saved} " +
                             $"(скоро {sh.Fast}), увезли чужие {sh.Lost}, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡, " +
                             $"до пациента {dCur:F0} м, " +
                             $"помощь {sh.AidT:F0}/{MedShiftSim.AidSec:F0} с");
            }
        }

        /// <summary>Демо-приёмка: пациент по курсу ТС в 24 м — автопрогон
        /// доезжает по прямой и оказывает помощь (в 10 м).</summary>
        private Vector3 DemoMedPoints(PlayerCar car)
        {
            var f = car.ForwardXZ();
            var p2 = car.Pos + f * 24f;
            float gy = _medAgent?.GroundAt?.Invoke(p2.X, p2.Y) ?? 0f;
            return new Vector3(p2.X, gy, p2.Y);
        }

        /// <summary>Луч-маркер вызова (синий — диспетчер 103).</summary>
        private void ShowMedMark(Vector3 p)
        {
            if (_medMark == null)
            {
                _medMark = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 14f },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.3f, 0.5f, 1f, 0.65f),
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = new Color(0.25f, 0.45f, 1f);
                m.EmissionEnergyMultiplier = 1.8f;
                _medMark.MaterialOverride = m;
                AddChild(_medMark);
            }
            _medMark.Position = new Vector3(p.X, p.Y + 7f, p.Z);
            _medMark.Visible = true;
        }

        private void HideMedMark()
        {
            if (_medMark != null) _medMark.Visible = false;
        }

        // ------------------------------------------------------------------
        // Ф17.25 (v0.110, GDD §8.2/§6.2): смена «полицейский» — «патруль +
        // вызовы диспетчера». Старт [X], диспетчер 02 отдаёт ближайшую драку
        // города (Fight — 1★ «мелочь: окрик/штраф» §6.2), [R] выезд, [E]
        // задержание on/off (12 м, 15 с); NPC-патруль разнял первым —
        // Missed. Тёмно-синее ТС + мигалка (§5.8).
        // ------------------------------------------------------------------

        /// <summary>Шаг смены «полицейский» (Main зовёт рядом с StepMedJob).
        /// Демо GOR_POLICE_DEMO=1 — автостарт, вызовы по курсу ТС,
        /// авто-задержание, автозакрытие после 3 задержанных.</summary>
        public void StepPoliceJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_POLICE_JOB") == "1";
            if (!job || agent?.Cam == null) return;
            _polAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_POLICE_DEMO") == "1";

            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_polEPrev;
            _polEPrev = eKey;
            bool rKey = Input.IsKeyPressed(Key.R);
            bool rPress = rKey && !_polRPrev;
            _polRPrev = rKey;
            bool xKey = Input.IsKeyPressed(Key.X);
            bool xPress = xKey && !_polXPrev;
            _polXPrev = xKey;
            if (demo) ePress = rPress = xPress = false;   // демо: без клавиш
            _polXCool -= dt;

            var sh = _polShift;
            bool inCar = agent.InCar && agent.Car != null;
            Vector2 pos = inCar
                ? agent.Car.Pos
                : new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);

            // закрытие смены: [X], в демо — после 3 задержанных
            if (sh.Active && (xPress || (demo && sh.Arrests >= 3)))
            {
                float pay = PoliceShiftSim.EndShift(sh);
                EconomySim.PlayerWallet += pay;
                float total = pay + sh.PaySum + sh.BonusSum;
                ShowToast($"Смена закрыта: итого +{total:0.0} ₡, " +
                          $"задержаний {sh.Arrests}, упущено {sh.Missed}");
                GD.Print($"[pol-metrics] смена закрыта: вызовов {sh.Issued}, " +
                         $"задержаний {sh.Arrests} (оперативно {sh.Fast}), " +
                         $"штрафов выписано {sh.Fines}, разняли чужие " +
                         $"{sh.Missed}, оплаты {sh.PaySum:0.0} ₡, бонусы " +
                         $"{sh.BonusSum:0.0} ₡, база {pay:0} ₡ (§8.2), " +
                         $"итого +{total:0.0} ₡");
                if (demo)
                {
                    if (_polAgent != null && _polAgent.InCar)
                        _polAgent.ToggleCar();   // выход из ТС — лог CI чистый
                    _polAgent.PolDemoQuit = true;
                }
                _polArrest = false;
                _polPending = null;
                HidePolMark();
                _polHint = "";
                _polXCool = 0.6f;   // одна рамка — одно действие по [X]
                return;
            }

            // старт: автоматически один раз; повторная смена — снова [X]
            if (!sh.Active && (!_polStarted || (xPress && _polXCool <= 0f)))
            {
                _polShift = new PoliceShift
                { Active = true, StartHours = _hoursAbs };
                _polStarted = true;
                ShowToast("Смена полицейского: диспетчер 02 отдаёт вызовы — [R] выезд");
                GD.Print("[pol] смена начата (GOR_POLICE_JOB=1, задержание " +
                         "15 ₡ + штраф выписан, бонус «оперативно» 25 %, " +
                         "база 60 ₡ §8.2)");
            }
            sh = _polShift;
            if (!sh.Active) return;

            if (inCar && !_polPainted)
            {
                agent.PaintPolice();   // §5.8: тёмно-синий кузов + мигалка
                _polPainted = true;
            }

            // гонка с NPC-патрулями: драку разняли чужие → Missed
            if (sh.Current is { IncidentId: >= 0 } curGone)
            {
                var incGone = FindIncident(curGone.IncidentId);
                if (incGone == null || incGone.Resolved)
                {
                    PoliceShiftSim.ForfeitNpc(sh);
                    _polDone.Add(curGone.IncidentId);
                    ShowToast($"Драку №{curGone.Id} разняли чужие — не задержан");
                }
            }

            float dCur = sh.Current != null
                ? pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z))
                : float.MaxValue;

            // демо-приёмка: вызовы по курсу ТС (подозреваемый в 24 м),
            // автоприём без клавиш
            if (demo && sh.Current == null && inCar)
            {
                var c = PoliceShiftSim.MakeCall(++_polCallId,
                    DemoPolicePoints(agent.Car), _hoursAbs);
                PoliceShiftSim.Accept(sh, c);
                ShowToast($"Выезд №{c.Id}: диспетчер 02 — драка впереди");
            }

            // диспетчер 02: держим один предложенный вызов до решения игрока
            if (!demo && sh.Current == null)
            {
                if (_polPending != null)
                {
                    var pin = _polPending.IncidentId >= 0
                        ? FindIncident(_polPending.IncidentId) : null;
                    if (pin == null || pin.Resolved)
                    {
                        // предложение умерло до приёма — ждать следующего
                        _polPending = null;
                    }
                }
                if (_polPending == null)
                {
                    float bd = float.MaxValue;
                    EmsSim.Incident best = null;
                    foreach (var inc in _emsIncidents)
                    {
                        if (inc.Kind != EmsSim.IncKind.Fight || inc.Resolved ||
                            _polDone.Contains(inc.Id)) continue;
                        float d = new Vector2(inc.Pos.X, inc.Pos.Z)
                            .DistanceTo(pos);
                        if (d < bd) { bd = d; best = inc; }
                    }
                    if (best != null)
                        _polPending = PoliceShiftSim.MakeCall(++_polCallId,
                            best.Pos, _hoursAbs, best.Id);
                }
            }

            // телефон диспетчера 02: принять выезд [R]
            string phoneLine = _polPending != null && sh.Current == null
                ? $"[R] ВЫЕЗД №{_polPending.Id} · драка " +
                  $"{pos.DistanceTo(new Vector2(_polPending.Pos.X, _polPending.Pos.Z)):F0} м"
                : "";
            if (_polPending != null && sh.Current == null && rPress &&
                PoliceShiftSim.Accept(sh, _polPending))
            {
                ShowToast($"Выезд №{sh.Current.Id} принят — к подозреваемому " +
                          $"{pos.DistanceTo(new Vector2(sh.Current.Pos.X, sh.Current.Pos.Z)):F0} м");
                _polPending = null;
            }

            // задержание: [E] — вкл/выкл в радиусе 12 м; демо — авто при подходе
            string polLine = "";
            if (sh.Current is { } cur)
            {
                float dSus = pos.DistanceTo(
                    new Vector2(cur.Pos.X, cur.Pos.Z));
                bool inRange = dSus <= PoliceShiftSim.ArrestRange;
                if (ePress && inRange) _polArrest = !_polArrest;
                if (demo && inRange) _polArrest = true;
                if (PoliceShiftSim.StepArrest(sh, dt, _polArrest ? dSus : 999f))
                {
                    var (pay, bonus, fast) = PoliceShiftSim.Arrest(sh);
                    EconomySim.PlayerWallet += pay + bonus;
                    if (cur.IncidentId >= 0)
                    {
                        _polDone.Add(cur.IncidentId);
                        var inc = FindIncident(cur.IncidentId);
                        if (inc != null) inc.Resolved = true;   // патруль свободен
                    }
                    ShowToast($"Задержан №{cur.Id}: +{pay:0.0} ₡, штраф выписан" +
                              (fast ? $" +бонус {bonus:0.0} ₡ (оперативно)" : ""));
                    _polArrest = false;
                    HidePolMark();
                }
                else
                {
                    ShowPolMark(cur.Pos);
                    float pct = Math.Clamp(
                        sh.ArrestT / PoliceShiftSim.ArrestSec * 100f, 0f, 99f);
                    polLine = _polArrest && inRange
                        ? $"ПОЛИЦЕЙСКИЙ №{cur.Id} · задержание {pct:F0} %"
                        : $"ПОЛИЦЕЙСКИЙ №{cur.Id} · драка {dSus:F0} м" +
                          (inRange ? " [E] задержание"
                              : " — подъехать ближе (12 м)");
                }
            }
            else HidePolMark();
            _polHint = polLine.Length > 0
                ? (phoneLine.Length > 0 ? polLine + "\n" + phoneLine : polLine)
                : phoneLine;

            // демо: газ к подозреваемому / тормоз у точки задержания
            // (ведёт PlayerAgent); страховка: точка вне досягаемости
            // (перелетели на скорости или встали в затор) — переносим
            // вызов на 10 м по курсу ТС (демо-точки синтетические)
            if (demo && sh.Current is { IncidentId: < 0 } &&
                dCur > PoliceShiftSim.ArrestRange + 2f &&
                (dCur > 50f || MathF.Abs(agent.Car.Speed) < 0.6f))
                sh.Current.Pos = DemoPolicePoints(agent.Car);
            agent.PolDemoDrive = demo && inCar &&
                (sh.Current == null || dCur > 10f);
            agent.PolDemoBrake = demo && inCar && sh.Current != null &&
                dCur <= 10f && MathF.Abs(agent.Car.Speed) > 0.3f;

            // метрики смены (GOR_POLICE_METRICS=1, раз в 10 с)
            _polMetricTimer += dt;
            if (_polMetricTimer >= 10f)
            {
                _polMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_POLICE_METRICS") == "1")
                    GD.Print($"[pol-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"вызовов {sh.Issued}, задержаний {sh.Arrests} " +
                             $"(оперативно {sh.Fast}), разняли чужие {sh.Missed}, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡, " +
                             $"до подозреваемого {dCur:F0} м, " +
                             $"задержание {sh.ArrestT:F0}/{PoliceShiftSim.ArrestSec:F0} с");
            }
        }

        /// <summary>Демо-приёмка: драка по курсу ТС в 24 м — автопрогон
        /// доезжает по прямой и задерживает (в 12 м).</summary>
        private Vector3 DemoPolicePoints(PlayerCar car)
        {
            var f = car.ForwardXZ();
            var p2 = car.Pos + f * 24f;
            float gy = _polAgent?.GroundAt?.Invoke(p2.X, p2.Y) ?? 0f;
            return new Vector3(p2.X, gy, p2.Y);
        }

        /// <summary>Луч-маркер вызова (сине-фиолетовый — диспетчер 02).</summary>
        private void ShowPolMark(Vector3 p)
        {
            if (_polMark == null)
            {
                _polMark = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 14f },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.5f, 0.35f, 1f, 0.65f),
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = new Color(0.45f, 0.3f, 1f);
                m.EmissionEnergyMultiplier = 1.8f;
                _polMark.MaterialOverride = m;
                AddChild(_polMark);
            }
            _polMark.Position = new Vector3(p.X, p.Y + 7f, p.Z);
            _polMark.Visible = true;
        }

        private void HidePolMark()
        {
            if (_polMark != null) _polMark.Visible = false;
        }

        // ------------------------------------------------------------------
        // Ф17.26 (v0.111, GDD §8.2/§8.1): смена «продавец» — «смена в
        // магазине (витрина)», оценка «касса за смену», база 30 ₡. Касса —
        // ближайший интерактив «shop» в 25 м или витрина у места старта
        // (решение v1 — POI-магазины редки). Покупатели-педы (PassengerVis,
        // §4.5) приходят сами: подход → очередь (≤3), терпение 25 с →
        // ушли; у кассы обслуживание 4 с — идёт при игроке в 6 м и [E]-
        // режиме (демо — всегда), продажа — случайный товар
        // EconomySim.ShopMenu (цены §8.1: вода 2 … сувенир 15 ₡).
        // ------------------------------------------------------------------

        /// <summary>Шаг смены «продавец» (Main зовёт рядом с StepPoliceJob).
        /// Демо GOR_SHOP_DEMO=1 — автостарт (витрина у точки спавна),
        /// авто-обслуживание, автозакрытие при кассе ≥ 150 ₡.</summary>
        public void StepShopJob(PlayerAgentNode agent, double delta)
        {
            bool job = System.Environment.GetEnvironmentVariable(
                "GOR_SHOP_JOB") == "1";
            if (!job || agent?.Cam == null) return;
            _shopAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_SHOP_DEMO") == "1";

            bool eKey = Input.IsKeyPressed(Key.E);
            bool ePress = eKey && !_shopEPrev;
            _shopEPrev = eKey;
            bool xKey = Input.IsKeyPressed(Key.X);
            bool xPress = xKey && !_shopXPrev;
            _shopXPrev = xKey;
            if (demo) { ePress = false; _shopServeOn = true; }
            _shopXCool -= dt;

            var sh = _shopShift;
            var ppos = new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);

            // закрытие: [X], в демо — касса ≥ GoodCash (показ бонуса
            // «оживлённая витрина» гарантирован)
            if (sh.Active && (xPress || (demo && sh.Cash >= ShopShiftSim.GoodCash)))
            {
                float basePay = ShopShiftSim.EndShift(sh);
                float bonus = ShopShiftSim.Bonus(sh);
                EconomySim.PlayerWallet += basePay + bonus;
                float total = basePay + bonus;
                ShowToast($"Смена закрыта: касса {sh.Cash:0.0} ₡ за смену, " +
                          $"итого +{total:0.0} ₡");
                GD.Print($"[shop-metrics] смена закрыта: покупателей " +
                         $"{sh.Served + sh.Walked}, обслужено {sh.Served}, " +
                         $"ушли без покупки {sh.Walked}, касса {sh.Cash:0.0} ₡ " +
                         $"(§8.2), база {basePay:0} ₡" +
                         (bonus > 0f
                             ? $", бонус «оживлённая витрина» {bonus:0.0} ₡"
                             : "") +
                         $", итого +{total:0.0} ₡");
                if (demo) _shopAgent.ShopDemoQuit = true;
                foreach (var ped in _shopPeds) ped.Vis.QueueFree();
                _shopPeds.Clear();
                HideShopMark();
                _shopHint = "";
                _shopXCool = 0.6f;   // одна рамка — одно действие по [X]
                return;
            }

            // старт: автоматически один раз; повторная смена — снова [X]
            if (!sh.Active && (!_shopStarted || (xPress && _shopXCool <= 0f)))
            {
                _shopShift = new ShopShift
                { Active = true, StartHours = _hoursAbs };
                _shopStarted = true;
                bool found = false;
                foreach (var it in _interactables)
                    if (it.Kind == "shop" && new Vector2(it.Pos.X, it.Pos.Z)
                            .DistanceTo(ppos) <= 25f)
                    {
                        _shopCounter = it.Pos;
                        found = true;
                        break;
                    }
                if (found)
                    ShowToast("Смена продавца: касса у магазина — [E] у кассы");
                else
                {
                    float gy = _shopAgent?.GroundAt?.Invoke(ppos.X, ppos.Y) ?? 0f;
                    _shopCounter = new Vector3(ppos.X, gy, ppos.Y);
                    ShowToast("Смена продавца: магазина рядом нет — витрина у места старта");
                }
                var to = ppos - new Vector2(_shopCounter.X, _shopCounter.Z);
                _shopFace = to.Length() > 0.5f
                    ? to.Normalized() : new Vector2(1f, 0f);
                ShowShopMark(_shopCounter);
                GD.Print("[shop] смена начата (GOR_SHOP_JOB=1, обслуживание " +
                         "4 с, терпение 25 с, очередь ≤3, бонус «оживлённая " +
                         "витрина» 25 % при кассе ≥ 150 ₡, база 30 ₡ §8.2)");
            }
            sh = _shopShift;
            if (!sh.Active) return;

            float dCounter = ppos.DistanceTo(
                new Vector2(_shopCounter.X, _shopCounter.Z));

            // спавн покупателей: вход в 9 м против направления очереди
            _shopSpawnT -= dt;
            if (_shopSpawnT <= 0f &&
                _shopPeds.Count < ShopShiftSim.QueueMax + 4)
            {
                _shopSpawnT = demo ? 6f : 9f;
                var vis = PassengerVis.Make(_shopCustId % 4, false);
                AddChild(vis);
                var dir = new Vector2(-_shopFace.X, -_shopFace.Y);
                var sp = _shopCounter + new Vector3(dir.X, 0, dir.Y) * 9f;
                var ped = new ShopPed
                {
                    C = ShopShiftSim.MakeCustomer(++_shopCustId),
                    Vis = vis,
                    Pos = sp,
                    Target = QueueSlot(_shopPeds.Count),
                };
                float gy = _shopAgent?.GroundAt?.Invoke(sp.X, sp.Z)
                    ?? _shopCounter.Y;
                vis.Position = new Vector3(sp.X, gy, sp.Z);
                vis.Basis = PassengerVis.FaceBasis(_shopFace);
                _shopPeds.Add(ped);
            }

            // подход и терпение: не дошёл/не дождался за 25 с — ушёл
            for (int i = _shopPeds.Count - 1; i >= 0; i--)
            {
                var ped = _shopPeds[i];
                if (ped.Serving) continue;   // на кассе терпение стоит
                if (ShopShiftSim.StepPatience(ped.C, dt))
                {
                    if (ShopShiftSim.WalkOff(sh, ped.C))
                        ShowToast("Покупатель ушёл без покупки");
                    ped.Vis.QueueFree();
                    _shopPeds.RemoveAt(i);
                    continue;
                }
                var tp = new Vector2(ped.Target.X, ped.Target.Z);
                var cp = new Vector2(ped.Pos.X, ped.Pos.Z);
                float d = cp.DistanceTo(tp);
                if (d > 0.35f)
                {
                    var dir2 = (tp - cp) / d;
                    ped.Pos += new Vector3(dir2.X, 0, dir2.Y) *
                               MathF.Min(1.4f * dt, d);
                    float gy = _shopAgent?.GroundAt
                        ?.Invoke(ped.Pos.X, ped.Pos.Z) ?? _shopCounter.Y;
                    ped.Vis.Position = new Vector3(ped.Pos.X, gy, ped.Pos.Z);
                    ped.Vis.Basis = PassengerVis.FaceBasis(dir2);
                }
                else ped.Queued = true;
            }

            // очередь: пересчёт целей по индексу (после ухода — подтягиваются)
            int slot = 0;
            foreach (var ped in _shopPeds)
                if (ped.Queued && !ped.Serving &&
                    slot < ShopShiftSim.QueueMax)
                    ped.Target = QueueSlot(slot++);

            // свободная касса — первый в очереди (автоматом, v1)
            if (sh.Serving == null)
                foreach (var ped in _shopPeds)
                    if (ped.Queued && !ped.Serving)
                    {
                        if (ShopShiftSim.BeginSale(sh, ped.C))
                        {
                            ped.Serving = true;
                            ped.Target = QueueSlot(0);
                        }
                        break;
                    }

            // обслуживание: 4 с, идёт при игроке в 6 м и [E]-режиме
            if (ePress && dCounter <= 6f && sh.Serving != null)
                _shopServeOn = !_shopServeOn;
            if (sh.Serving != null && _shopServeOn && dCounter <= 6f &&
                ShopShiftSim.StepSale(sh, dt))
            {
                var pedS = _shopPeds.Find(p => p.Serving);
                var (name, price) = ShopShiftSim.Sell(sh);
                ShowToast($"Продано: {name} {price:0} ₡ — касса {sh.Cash:0} ₡");
                if (pedS != null)
                {
                    pedS.Vis.QueueFree();
                    _shopPeds.Remove(pedS);
                }
            }

            // HUD
            string shopLine;
            if (sh.Serving != null)
                shopLine = dCounter > 6f
                    ? $"ПРОДАВЕЦ · касса {sh.Cash:0} ₡ · покупатель ждёт — вернуться к кассе (6 м)"
                    : _shopServeOn
                        ? $"ПРОДАВЕЦ · касса {sh.Cash:0} ₡ · обслуживание " +
                          $"{Math.Clamp(sh.SaleT / ShopShiftSim.SaleSec * 100f, 0f, 99f):F0} %"
                        : $"ПРОДАВЕЦ · касса {sh.Cash:0} ₡ · [E] обслужить";
            else
                shopLine = $"ПРОДАВЕЦ · касса {sh.Cash:0} ₡ · " +
                           $"очередь {_shopPeds.Count}";
            _shopHint = shopLine;

            // метрики смены (GOR_SHOP_METRICS=1, раз в 10 с)
            _shopMetricTimer += dt;
            if (_shopMetricTimer >= 10f)
            {
                _shopMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_SHOP_METRICS") == "1")
                    GD.Print($"[shop-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"обслужено {sh.Served}, ушли {sh.Walked}, " +
                             $"касса {sh.Cash:0.0} ₡, в очереди {_shopPeds.Count}, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡, " +
                             $"до кассы {dCounter:F0} м");
            }
        }

        /// <summary>Точка очереди: перед кассой по направлению к игроку
        /// (slot 0 — у кассы).</summary>
        private Vector3 QueueSlot(int i) => _shopCounter +
            new Vector3(_shopFace.X, 0, _shopFace.Y) * (0.9f + 0.8f * i);

        /// <summary>Луч-маркер кассы (янтарный — витрина).</summary>
        private void ShowShopMark(Vector3 p)
        {
            if (_shopMark == null)
            {
                _shopMark = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 10f },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = new Color(1f, 0.75f, 0.2f, 0.65f),
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = new Color(1f, 0.7f, 0.15f);
                m.EmissionEnergyMultiplier = 1.8f;
                _shopMark.MaterialOverride = m;
                AddChild(_shopMark);
            }
            _shopMark.Position = new Vector3(p.X, p.Y + 5f, p.Z);
            _shopMark.Visible = true;
        }

        private void HideShopMark()
        {
            if (_shopMark != null) _shopMark.Visible = false;
        }

        // ------------------------------------------------------------------
        // Ф17.27 (v0.112, GDD §6.2): ЛИЧНЫЙ розыск игрока — звёзды 0–2.
        // Триггеры v1: угон (F на чужом → «сигнализация», шанс 40 %),
        // неуплата (долг → +1 звезда при окрике); удар — API готов, живой
        // хук v2. Ответ: виртуальный патруль (v1; интеграция с _emsUnits —
        // v2) едет к игроку 12 м/с; прибытие < 12 м → окрик (окно 10 с,
        // [E] — штраф 40 ₡×звёзды); игнор → 2★ преследование, настижение
        // < 8 м — задержание (70 %, повтор раз в 10 с). Деэскалация — вне
        // видимости (< 60 м) 30 с ×2^(звёзды-1) (§6.2). HUD: звёзды
        // «пустые/полные» сверху-справа (§UI). Демо GOR_WANTED_DEMO=1:
        // синтетические нарушения → окрик → подчинение → окрик → побег →
        // задержание (долг при пустом кошельке).
        // ------------------------------------------------------------------

        /// <summary>Шаг личного розыска игрока (Main зовёт рядом с
        /// StepShopJob). Демо GOR_WANTED_DEMO=1 — автоскрипт и выход.</summary>
        /// <summary>Ф17.31 (v0.116, §6.2 «удар»): общий путь удара пешехода —
        /// offense Hit, паника жертвы (12 с) и свидетелей в 15 м (10 с),
        /// toast + лог. Живой хук (касание на ходу) и демо-фаза 1 зовут
        /// один и тот же путь.</summary>
        private void HitPedestrian(PlayerWanted w, Resident victim,
            System.Collections.Generic.List<Resident> all)
        {
            int n = PedSim.PanicSpread(all, victim, 15f, 12f, 10f);
            PedSim.PanicWaves++;
            WantedSim.AddOffense(w, PlayerOffense.Hit, false, 0);
            ShowToast("Драка на улице! Вокруг разбегаются — " +
                      $"звёзд {w.Stars}");
            GD.Print($"[wan] удар пешехода: в панике {n}/{all?.Count ?? 0} " +
                     $"→ звёзд {w.Stars}");
        }

        /// <summary>Ф17.31: ближайший «бьющийся» житель — не в автобусе
        /// (BusRef == null); null — жителей нет.</summary>
        private Resident NearestWalkingResident(Vector2 ppos)
        {
            Resident best = null;
            float bd = 1e9f;
            if (_residents == null) return null;
            foreach (var r in _residents)
            {
                if (r == null || r.BusRef != null) continue;
                float d = new Vector2(r.Pos.X, r.Pos.Z).DistanceTo(ppos);
                if (d < bd) { bd = d; best = r; }
            }
            return best;
        }

        /// <summary>Ф17.31: сколько жителей сейчас в панике (для метрик).</summary>
        private int PanicCount()
        {
            int n = 0;
            if (_residents != null)
                foreach (var r in _residents)
                    if (r != null && r.PanicT > 0f) n++;
            return n;
        }

        public void StepWanted(PlayerAgentNode agent, double delta)
        {
            if (agent?.Cam == null) return;
            _wantedAgent = agent;
            float dt = (float)delta;
            bool demo = System.Environment.GetEnvironmentVariable(
                "GOR_WANTED_DEMO") == "1";
            var w = _wanted;
            var ppos = new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z);
            // дом игрока (Ф17.30 «сон дома»): точка первого известного
            // положения = спавн-зона; сон — [E] рядом с ней
            if (!_wantedHomeSet)
            {
                _wantedHome = new Vector3(ppos.X, agent.Cam.PedPos.Y, ppos.Y);
                _wantedHomeSet = true;
            }

            // ДТП с побегом (Ф17.30 §6.2): удар городской машины на ходу —
            // +1 звезда («нарушение замечено»); тычок в пробке не считается
            _wanCrashCd -= dt;
            if (agent.InCar && agent.Car != null && _wanCrashCd <= 0f &&
                WantedSim.CrashIsOffense(MathF.Abs(agent.Car.Speed)))
            {
                var cars = _simCars;
                if (cars != null)
                    foreach (var c in cars)
                    {
                        if (c == null || c.Link == null) continue;
                        if (new Vector2(c.Pos.X, c.Pos.Z).DistanceTo(ppos)
                            < 3.2f)
                        {
                            _wanCrashCd = 5f;
                            WantedSim.AddOffense(w, PlayerOffense.Crash,
                                false, 0);
                            ShowToast("ДТП с побегом! Полиция вас ищет — " +
                                      $"звёзд {w.Stars}");
                            GD.Print($"[wan] ДТП: удар городской машины " +
                                     $"на ходу → звёзд {w.Stars}");
                            break;
                        }
                    }
            }

            // удар пешехода (Ф17.31 §6.2 «удар»): касание жителя на ходу;
            // скорость игрока — из дельты PedPos (порог 8 м/с отсекает
            // телепорты и arrest-сдвиги)
            _wanHitCd -= dt;
            _wanPedSpeed = dt > 0f ? ppos.DistanceTo(_wanPrevPedPos) / dt : 0f;
            _wanPrevPedPos = ppos;
            if (!agent.InCar && _wanHitCd <= 0f && _residents is { Count: > 0 })
                foreach (var r in _residents)
                {
                    if (r == null || r.BusRef != null) continue;
                    if (PedSim.IsHitPush(
                            new Vector2(r.Pos.X, r.Pos.Z).DistanceTo(ppos),
                            _wanPedSpeed))
                    {
                        _wanHitCd = 3f;
                        HitPedestrian(w, r, _residents);
                        break;
                    }
                }

            // триггер угона: игрок сел в чужое ТС (§7: F на чужом)
            if (agent.CarEnterCount != _wantedCarEnters)
            {
                _wantedCarEnters = agent.CarEnterCount;
                if (!demo && WantedSim.AddOffense(w, PlayerOffense.Theft,
                        rollSignal: true, GD.Randi()))
                    ShowToast("Сигнализация! Угон замечен — розыск ★, патруль выехал");
                else if (!demo)
                    ShowToast("Сели в ТС (сигнализация не сработала)");
            }

            // демо-сценарий: удар → окрик/подчинение → удар → побег → задержание
            if (demo)
            {
                _wanDemoT += dt;
                if (_wanDemoPhase == 0 && _wanDemoT >= 8f)
                {
                    _wanDemoPhase = 1;
                    var victim = NearestWalkingResident(ppos);
                    if (victim != null)
                    {
                        // живой хук «удара» вместо синтетики: тот же путь,
                        // что и касание на ходу (offense + паника свидетелей)
                        HitPedestrian(w, victim, _residents);
                        ShowToast("[demo] нарушение: удар — розыск ★, патруль выехал");
                    }
                    else
                    {
                        WantedSim.AddOffense(w, PlayerOffense.Hit, false, 0);
                        ShowToast("[demo] нарушение: удар — розыск ★, патруль выехал");
                    }
                }
                else if (_wanDemoPhase == 2 && _wanDemoT >= 45f)
                {
                    _wanDemoPhase = 3;
                    WantedSim.AddOffense(w, PlayerOffense.Hit, false, 0);
                    ShowToast("[demo] повторное нарушение — розыск ★, патруль выехал");
                }
                else if ((_wanDemoPhase == 4 || _wanDemoPhase == 7 ||
                          _wanDemoPhase == 10) && _wanDemoT >= _wanDemoNextT)
                {
                    // фазы C/D/E: серия нарушений → эскалация «повтор»
                    WantedSim.AddOffense(w, PlayerOffense.Hit, false, 0);
                    _wanDemoOffs++;
                    if (_wanDemoPhase == 7)
                        GD.Print($"[wan-demo] фаза D offense {_wanDemoOffs}/6 — звёзд {w.Stars}");
                    if (_wanDemoPhase == 10)
                        GD.Print($"[wan-demo] фаза E offense {_wanDemoOffs}/1 — звёзд {w.Stars}");
                    ShowToast($"[demo] серия нарушений {_wanDemoOffs}/6 — звёзд {w.Stars}");
                    // фаза E: ровно 1 нарушение (1★, без преследования —
                    // 2★ уже Chased и сон недоступен) → сон дома
                    int lim = _wanDemoPhase == 10 ? 1 : 6;
                    if (_wanDemoOffs >= lim)
                        _wanDemoPhase = _wanDemoPhase == 4 ? 5
                            : _wanDemoPhase == 7 ? 8 : 11;
                    else
                        _wanDemoNextT = _wanDemoT +
                            (demo && _wanDemoPhase == 7 ? 1f : 2f);
                }
            }

            // патрули §6.2: состав по звёздам (EmsSim.PoliceUnitsFor —
            // 2/2/2/6/8/12 юнитов; 5–6★ + спецподразделение SwatUnitsFor)
            if (w.Stars != _wantedPatrolStars)
            {
                _wantedPatrolStars = w.Stars;
                RebuildWantedPatrols(agent, w.Stars);
            }
            float dPat = 999f;
            for (int i = 0; i < _wantedPatrols.Count; i++)
            {
                var pt = _wantedPatrols[i];
                var tp = new Vector2(ppos.X, ppos.Y);
                var cp = new Vector2(pt.X, pt.Z);
                float d = cp.DistanceTo(tp);
                if (d < dPat) dPat = d;
                if (d > 1f)
                {
                    var dir2 = (tp - cp) / d;
                    var np = cp + dir2 * MathF.Min(12f * dt, d);
                    _wantedPatrols[i] = new Vector3(np.X, pt.Y, np.Y);
                }
            }
            // реальные юниты города (Ф17.29): полиция/SWAT рядом с игроком
            // участвует в окрике/задержании и держит «видимость» — деэскалация
            // честно тает только когда рядом никого (виртуального или реального)
            foreach (var ru in _emsUnits)
            {
                if (ru.Kind != EmsSim.UnitKind.Police &&
                    ru.Kind != EmsSim.UnitKind.Swat) continue;
                float dr = new Vector2(ru.Pos.X, ru.Pos.Z).DistanceTo(ppos);
                if (dr < dPat) dPat = dr;
            }
            UpdateWantedMarks(w.Stars >= 1);

            // видимость и деэскалация (§6.2: 30 с ×2^(звёзды-1))
            bool visible = dPat < 60f;
            if (WantedSim.StepHide(w, dt, visible))
                ShowToast($"Розыск тает: звёзд {w.Stars}");

            // окрик: ближайший патруль прибыл (< 12 м) и ещё не кричал
            if (_wantedPatrols.Count > 0 && w.Stars >= 1 && !_wantedShouted &&
                dPat < 12f)
            {
                _wanFine = WantedSim.Shout(w);
                _wantedShouted = true;
                _wantedShoutT = WantedSim.ShoutWindowSec;
                ShowToast($"ПОЛИЦЕЙСКИЙ: стой! штраф {_wanFine:0} ₡ — " +
                          $"[E] подчиниться ({WantedSim.ShoutWindowSec:0} с)");
                GD.Print($"[wan] окрик: звёзд {w.Stars}, штраф {_wanFine:0} ₡, " +
                         $"долгов {w.UnpaidCount} ({w.UnpaidSum:0} ₡)");
            }

            // окно подчинения: [E] — штраф; истекло — побег → 2★
            if (_wantedShouted)
            {
                bool eKey = Input.IsKeyPressed(Key.E);
                bool ePress = eKey && !_wanEPrev;
                _wanEPrev = eKey;
                if (_wanShoutedAt < 0f) _wanShoutedAt = 0f;
                _wanShoutedAt += dt;
                _wantedShoutT -= dt;
                if ((ePress && dPat < 15f) ||
                    (demo && _wanDemoPhase == 1 && _wanShoutedAt >= 3f))
                {
                    var (fine, paid) = WantedSim.Comply(w,
                        EconomySim.PlayerWallet);
                    if (paid)
                    {
                        EconomySim.PlayerWallet -= fine;
                        ShowToast($"Штраф {fine:0} ₡ оплачен — розыск снят");
                    }
                    else
                        ShowToast($"Неуплата: долг {fine:0} ₡ — при следующей встрече звезда вверх");
                    GD.Print($"[wan] подчинение: штраф {fine:0} ₡, оплачен {paid}, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡");
                    _wantedShouted = false;
                    _wanShoutedAt = -1f;
                    if (demo && _wanDemoPhase == 1) _wanDemoPhase = 2;
                }
                else if (_wantedShoutT <= 0f)
                {
                    WantedSim.Flee(w);
                    ShowToast("Побег! Розыск ★★ — преследование");
                    GD.Print("[wan] побег от окрика → 2★ преследование");
                    _wantedShouted = false;
                    _wanShoutedAt = -1f;
                }
            }

            // сон дома (Ф17.30 §6.2 «сброс до 0»): [E] рядом с домом при
            // розыске БЕЗ активного преследования — полиция не видит
            float dHome = new Vector2(_wantedHome.X, _wantedHome.Z)
                .DistanceTo(ppos);
            bool eHeld = Input.IsKeyPressed(Key.E);
            if (w.Stars >= 1 && !w.Chased && dHome < 8f && eHeld)
            {
                float hrs = WantedSim.SleepHome(w);
                if (hrs > 0f)
                {
                    _wantedHoursSkip += hrs;
                    _wanSkipTotal += hrs;
                    _wanSleepTotal += hrs;
                    ShowToast($"Ночёвка: розыск снят — пропущено {hrs:0} ч");
                    GD.Print($"[wan] сон дома: розыск 0, пропущено {hrs:0} ч " +
                             $"(всего {_wanSleepTotal:0} ч)");
                }
            }

            // преследование (≥2★): настижение < 8 м — задержание
            // (шанс по звёздам 50/70/90/95 %, повтор раз в 10 с);
            // блок-пост 4★+ (Ф17.29) — арест при < 10 м от поста
            float dPost = float.MaxValue;
            foreach (var bp in _wantedPosts)
            {
                float db = new Vector2(bp.X, bp.Z).DistanceTo(ppos);
                if (db < dPost) dPost = db;
            }
            _wantedRetryT -= dt;
            if (w.Chased && _wantedPatrols.Count > 0 &&
                (dPat < 8f || dPost < 10f) && _wantedRetryT <= 0f)
            {
                // фаза D-демо: попытки каждые 4 с (quit до перецентрирования)
                _wantedRetryT = demo && _wanDemoPhase >= 7 ? 4f : 10f;
                var (caught, fine, conf, skip) = WantedSim.TryTakeDown(w,
                    EconomySim.PlayerWallet, GD.Randi());
                if (caught)
                {
                    bool paid = EconomySim.PlayerWallet >= fine;
                    if (paid) EconomySim.PlayerWallet -= fine;
                    // демо (Ф17.28-29): аресты без телепорта — телепорт
                    // запускает стрим-перецентрирование и полный rebuild мэша
                    // (десятки минут без вывода в headless-рендере арены, не
                    // код проекта); телепорт/участок проверены CI v0.113 и
                    // логами попыток этой фичи, здесь — строки и часы
                    bool demoSkipTele = demo && _wanDemoPhase >= 5;
                    if (conf)
                    {
                        // §6.2 «задержание»: конфискация угнанного + участок
                        // (amenity=police) — телепорт с пропуском часов
                        if (agent.InCar && !demoSkipTele)
                        {
                            agent.ToggleCar();
                            if (agent.Car != null)
                            {
                                var angC = (float)GD.RandRange(0.0,
                                    System.Math.Tau);
                                agent.Car.Pos = new Vector2(
                                    ppos.X + MathF.Cos(angC) * 400f,
                                    ppos.Y + MathF.Sin(angC) * 400f);
                                agent.Car.Speed = 0f;
                            }
                        }
                        EmsSim.ConfiscationsTotal++;
                        if (skip > 0f && !demoSkipTele)
                        {
                            _wantedHoursSkip += skip;
                            _wanSkipTotal += skip;
                        }
                        var st = demoSkipTele
                            ? null : NearestPoliceStation(ppos);
                        if (st.HasValue)
                        {
                            float gy = _wantedAgent?.GroundAt?.Invoke(
                                st.Value.X, st.Value.Z)
                                ?? agent.Cam.PedPos.Y;
                            agent.Cam.SetPedestrianAt(new Vector3(
                                st.Value.X, gy + 1.7f, st.Value.Z));
                        }
                        ShowToast($"Задержан! Конфискация ТС, участок — пропущено {skip:0} ч");
                        GD.Print($"[wan] задержание: штраф {fine:0} ₡, оплачен {paid}, " +
                                 $"конфискация ТС, участок {(demoSkipTele ? "CI-фаза D без телепорта" : (st.HasValue ? "есть" : "нет в данных"))}, " +
                                 $"пропуск {(demoSkipTele ? 0 : skip):0} ч, долг {w.UnpaidSum:0} ₡, " +
                                 $"кошелёк {EconomySim.PlayerWallet:0.0} ₡" +
                                 (dPat >= 8f ? ", у блок-поста" : ""));
                    }
                    else
                    {
                        ShowToast(paid
                            ? $"Задержан! Штраф {fine:0} ₡ оплачен — розыск снят"
                            : $"Задержан! Штраф {fine:0} ₡ — неуплата в долг ({w.UnpaidSum:0} ₡)");
                        GD.Print($"[wan] задержание: штраф {fine:0} ₡, оплачен {paid}, " +
                                 $"долг {w.UnpaidSum:0} ₡, кошелёк {EconomySim.PlayerWallet:0.0} ₡");
                    }
                    RebuildWantedPatrols(agent, 0);
                    _wantedPatrolStars = 0;
                    _wantedShouted = false;
                    if (demo)
                    {
                        if (_wanDemoPhase == 3)
                        {
                            _wanDemoPhase = 4;
                            _wanDemoNextT = _wanDemoT + 3f;
                            _wanDemoOffs = 0;
                        }
                        else if (_wanDemoPhase >= 5)
                        {
                            _wanDemoPhase = _wanDemoPhase <= 6 ? 6 : 10;
                            if (_wanDemoPhase == 10)
                            {
                                _wanDemoNextT = _wanDemoT + 1.5f;
                                _wanDemoOffs = 0;
                                GD.Print("[wan-demo] финальный арест — фаза E (сон дома)");
                            }
                        }
                    }
                }
                else
                {
                    ShowToast("Патруль упустил — повторная попытка");
                    GD.Print("[wan] попытка задержания не удалась (" +
                             $"{WantedSim.TakedownChanceFor(Math.Max(w.Stars, 1))} %)");
                }
            }

            // пауза после 6★-ареста с участком, затем фаза D (Ф17.29):
            // повторная серия → 6★ → арест (возможно у блок-поста);
            // тайминги сжаты — quit до стрим-перецентрирования (headless)
            if (demo && _wanDemoPhase == 6)
            {
                _wanDemoQuitT += dt;
                if (_wanDemoQuitT >= 1f)
                {
                    _wanDemoPhase = 7;
                    _wanDemoNextT = _wanDemoT + 1f;
                    _wanDemoOffs = 0;
                    GD.Print("[wan-demo] фаза D: повторная серия нарушений");
                }
            }

            // фаза E (Ф17.30): сон дома — розыск снят, пропуск 8 ч;
            // страховка от зависания: если сон недоступен (преследование
            // под носом) — выходим без него
            if (demo && _wanDemoPhase == 11)
            {
                float hrs = WantedSim.SleepHome(w);
                if (hrs > 0f)
                {
                    _wantedHoursSkip += hrs;
                    _wanSkipTotal += hrs;
                    _wanSleepTotal += hrs;
                    _wanDemoPhase = 12;
                    _wanDemoQuitT = 0f;
                    GD.Print($"[wan-demo] фаза E: сон дома — розыск 0, пропущено {hrs:0} ч");
                    ShowToast("[demo] Ночёвка: розыск снят — пропущено 8 ч");
                }
                else if (_wanDemoT >= _wanDemoNextT + 6f)
                {
                    _wanDemoPhase = 12;
                    _wanDemoQuitT = 0f;
                    GD.Print("[wan-demo] фаза E: сон недоступен (преследование) — выход");
                }
            }

            // завершение демо-сценария (после сна дома в фазе E);
            // пауза 0.8 с — успеть до стрим-перецентрирования (headless)
            if (demo && _wanDemoPhase == 12)
            {
                _wanDemoQuitT += dt;
                if (_wanDemoQuitT >= 0.8f)
                {
                    _wanDemoPhase = 13;
                    GD.Print($"[wan-demo] сценарий завершён: нарушений " +
                             $"{w.OffensesTotal}, задержаний 3, долг {w.UnpaidSum:0} ₡, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡, пропущено {_wanSkipTotal:0} ч " +
                             $"(сон {_wanSleepTotal:0} ч), блок-постов {_wantedPosts.Count}, " +
                             $"волн паники {PedSim.PanicWaves}");
                    _wantedAgent.WantedDemoQuit = true;
                }
            }

            // HUD: звёзды «пустые/полные» сверху-справа (§UI)
            string stars = "";
            for (int i = 0; i < 6; i++) stars += i < w.Stars ? "★" : "☆";
            _wantedHint = w.Stars > 0 || w.UnpaidCount > 0
                ? $"РОЗЫСК {stars}" +
                  (w.Stars >= 5 ? " · SWAT" : "") +
                  (w.Chased ? " · преследование" : "") +
                  (w.UnpaidCount > 0 ? $" · долг {w.UnpaidSum:0} ₡" : "") +
                  (w.Stars >= 1 && !w.Chased && _wantedHomeSet &&
                   _wantedAgent?.Cam != null &&
                   new Vector2(_wantedHome.X, _wantedHome.Z).DistanceTo(
                       new Vector2(_wantedAgent.Cam.PedPos.X,
                           _wantedAgent.Cam.PedPos.Z)) < 12f
                       ? " · [E] ночевать (снимет розыск)" : "")
                : "";
            UpdateWantedLabel();

            // метрики розыска (GOR_WANTED_METRICS=1, раз в 10 с)
            _wantedMetricTimer += dt;
            if (_wantedMetricTimer >= 10f)
            {
                _wantedMetricTimer = 0f;
                if (System.Environment.GetEnvironmentVariable(
                        "GOR_WANTED_METRICS") == "1")
                    GD.Print($"[wan-metrics] t_city={_hoursAbs % 24.0:F1} ч: " +
                             $"звёзд {w.Stars}, юнитов {_wantedPatrols.Count} " +
                             $"(SWAT {EmsSim.SwatUnitsFor(w.Stars)}), " +
                             $"блок-постов {_wantedPosts.Count} " +
                             $"(перекрёстков {Graph?.Junctions.Count ?? 0}), реальных рядом " +
                             $"{EmsSim.PoliceUnitsNear(_emsUnits, ppos, 250f)}, " +
                             $"преследование {w.Chased}, " +
                             $"до патруля {(dPat < 999f ? dPat : -1):F0} м, " +
                             $"нарушений {w.OffensesTotal}, долг {w.UnpaidSum:0} ₡, " +
                             $"кошелёк {EconomySim.PlayerWallet:0.0} ₡, " +
                             $"пропущено {_wanSkipTotal:0} ч, " +
                             $"пешеходов {_residents?.Count ?? 0} " +
                             $"(в панике {PanicCount()}), вызовов свидетелей " +
                             $"{PedSim.PanicCalls}");
            }
        }

        /// <summary>HUD-звёзды розыска: ленивый Label сверху-справа (§UI).</summary>
        private void UpdateWantedLabel()
        {
            if (_wantedLabel == null)
            {
                _wantedLayer = new CanvasLayer { Layer = 6 };
                _wantedLabel = new Label();
                var ls = new LabelSettings
                {
                    FontSize = 18,
                    FontColor = new Color(1f, 0.3f, 0.25f),
                    OutlineSize = 6,
                    OutlineColor = new Color(0f, 0f, 0f, 0.9f),
                };
                _wantedLabel.LabelSettings = ls;
                _wantedLabel.SetAnchorsAndOffsetsPreset(
                    Control.LayoutPreset.TopRight);
                _wantedLabel.OffsetLeft = -300f;
                _wantedLabel.OffsetTop = 14f;
                _wantedLabel.OffsetRight = -16f;
                _wantedLabel.GrowHorizontal = Control.GrowDirection.Begin;
                _wantedLabel.HorizontalAlignment = HorizontalAlignment.Right;
                _wantedLayer.AddChild(_wantedLabel);
                AddChild(_wantedLayer);
            }
            _wantedLabel.Text = _wantedHint;
            _wantedLabel.Visible = _wantedHint.Length > 0;
        }

        /// <summary>Пересборка патрулей розыска по звёздам (Ф17.28-29, §6.2):
        /// спавн вокруг игрока в 90–150 м — PoliceUnitsFor синих лучей
        /// (патруль) + SwatUnitsFor красных (спецподразделение 5–6★) +
        /// BlockPostsFor оранжевых лучей (блок-посты 4★+, статичные);
        /// 0★ — очистка.</summary>
        private void RebuildWantedPatrols(PlayerAgentNode agent, int stars)
        {
            _wantedPatrols.Clear();
            _wantedShouted = false;
            _wanShoutedAt = -1f;
            _wantedRetryT = 0f;
            int nP = stars >= 1 ? EmsSim.PoliceUnitsFor(stars) : 0;
            int nS = stars >= 5 ? EmsSim.SwatUnitsFor(stars) : 0;
            int nB = stars >= 4 ? EmsSim.BlockPostsFor(stars) : 0;
            _wantedPoliceN = nP;
            for (int i = 0; i < nP + nS; i++)
            {
                var ang = (float)GD.RandRange(0.0, System.Math.Tau);
                var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
                var sp = agent.Cam.PedPos +
                         new Vector3(dir.X, 0, dir.Y) * (90f + (i % 5) * 15f);
                _wantedPatrols.Add(new Vector3(sp.X,
                    _wantedAgent?.GroundAt?.Invoke(sp.X, sp.Z)
                        ?? agent.Cam.PedPos.Y, sp.Z));
            }
            // блок-посты — на ключевых узлах дорог (Ф17.30: перекрёстки
            // RoadGraph, приоритет светофорным); нет графа — круг 120–200 м
            _wantedPosts.Clear();
            var js = Graph?.Junctions;
            if (js != null && js.Count > 0)
            {
                var spots = RoadGraph.BlockPostJunctions(js,
                    new Vector2(agent.Cam.PedPos.X, agent.Cam.PedPos.Z),
                    nB, 60f, 250f);
                foreach (var j in spots)
                    _wantedPosts.Add(new Vector3(j.Pos.X,
                        _wantedAgent?.GroundAt?.Invoke(j.Pos.X, j.Pos.Z)
                            ?? agent.Cam.PedPos.Y, j.Pos.Z));
            }
            for (int i = _wantedPosts.Count; i < nB; i++)
            {
                var angB = (float)(System.Math.Tau * i / System.Math.Max(nB, 1)) + 0.5f;
                var dirB = new Vector2(MathF.Cos(angB), MathF.Sin(angB));
                var spB = agent.Cam.PedPos +
                          new Vector3(dirB.X, 0, dirB.Y) * (120f + (i % 3) * 40f);
                _wantedPosts.Add(new Vector3(spB.X,
                    _wantedAgent?.GroundAt?.Invoke(spB.X, spB.Z)
                        ?? agent.Cam.PedPos.Y, spB.Z));
            }
            EnsureWantedMarks(_wantedPatrolMarks, nP,
                new Color(0.25f, 0.45f, 1f, 0.65f), new Color(0.2f, 0.4f, 1f),
                10f, 0.5f);
            EnsureWantedMarks(_wantedSwatMarks, nS,
                new Color(1f, 0.15f, 0.1f, 0.75f), new Color(1f, 0.1f, 0.05f),
                10f, 0.5f);
            EnsureWantedMarks(_wantedPostMarks, nB,
                new Color(1f, 0.62f, 0.1f, 0.75f), new Color(1f, 0.55f, 0.05f),
                6f, 1.2f);
            UpdateWantedMarks(stars >= 1);
        }

        /// <summary>Лучи-маркеры патрулей/постов: ленивое создание до n
        /// штук с заданным цветом, высотой и радиусом.</summary>
        private void EnsureWantedMarks(List<MeshInstance3D> list, int n,
            Color alb, Color emis, float h, float rad)
        {
            while (list.Count < n)
            {
                var mk = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    { TopRadius = rad, BottomRadius = rad, Height = h },
                };
                var m = new StandardMaterial3D
                {
                    AlbedoColor = alb,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                };
                m.EmissionEnabled = true;
                m.Emission = emis;
                m.EmissionEnergyMultiplier = 2f;
                mk.MaterialOverride = m;
                mk.Visible = false;
                AddChild(mk);
                list.Add(mk);
            }
        }

        /// <summary>Позиции/видимость лучей: синие — первые _wantedPoliceN
        /// позиций патрулей, красные (SWAT) — остальные; оранжевые —
        /// статичные блок-посты (Ф17.29).</summary>
        private void UpdateWantedMarks(bool show)
        {
            for (int i = 0; i < _wantedPatrolMarks.Count; i++)
            {
                bool vis = show && i < _wantedPoliceN &&
                           i < _wantedPatrols.Count;
                _wantedPatrolMarks[i].Visible = vis;
                if (vis)
                    _wantedPatrolMarks[i].Position = new Vector3(
                        _wantedPatrols[i].X, _wantedPatrols[i].Y + 5f,
                        _wantedPatrols[i].Z);
            }
            for (int i = 0; i < _wantedSwatMarks.Count; i++)
            {
                int pi = _wantedPoliceN + i;
                bool vis = show && pi < _wantedPatrols.Count;
                _wantedSwatMarks[i].Visible = vis;
                if (vis)
                    _wantedSwatMarks[i].Position = new Vector3(
                        _wantedPatrols[pi].X, _wantedPatrols[pi].Y + 5f,
                        _wantedPatrols[pi].Z);
            }
            for (int i = 0; i < _wantedPostMarks.Count; i++)
            {
                bool vis = show && i < _wantedPosts.Count;
                _wantedPostMarks[i].Visible = vis;
                if (vis)
                    _wantedPostMarks[i].Position = new Vector3(
                        _wantedPosts[i].X, _wantedPosts[i].Y + 3f,
                        _wantedPosts[i].Z);
            }
        }

        /// <summary>Ближайший участок amenity=police (Ф17.28, GDD §6.2
        /// «участок: штраф + конфискация + время (телепорт с пропуском
        /// часов)»); null — участков нет в данных города.</summary>
        private Vector3? NearestPoliceStation(Vector2 pp)
        {
            Vector3? best = null;
            float bd = float.MaxValue;
            foreach (var p in OsmMeshBuilder.PoliceStations)
            {
                float d = new Vector2(p.X, p.Z).DistanceTo(pp);
                if (d < bd) { bd = d; best = p; }
            }
            return best;
        }

        /// <summary>Забрать накопленный пропуск часов (арест 4–6★ →
        /// участок, §6.2); Main применяет к _daytimeHour — авторитетный
        /// источник времени города (перезаписывает CityHours).</summary>
        public float TakeWantedTimeSkip()
        {
            float s = _wantedHoursSkip;
            _wantedHoursSkip = 0f;
            return s;
        }

        /// <summary>Ф17.19: 3D-пассажир смены таксиста (§4.5 — пассажир
        /// виден): стоит у точки посадки, после посадки сидит в кабине
        /// (Root ТС — следует за машиной), после высадки/просрочки снят.
        /// Кабина полупрозрачна — сидящего видно сквозь стекло.</summary>
        private void StepTaxiPax(PlayerAgentNode agent, TaxiShift sh,
            Vector2 carPos)
        {
            var cur = sh.Current;
            if (cur is { State: TaxiRideState.ToPickup } && _taxiPaxStanding == null)
            {
                _taxiPaxStanding = PassengerVis.Make(cur.Id % 4, false);
                AddChild(_taxiPaxStanding);
                _taxiPaxStanding.Position = new Vector3(
                    cur.Pickup.X, _taxiPuY + 0.02f, cur.Pickup.Y);
                Vector2 toCar = carPos - cur.Pickup;
                _taxiPaxStanding.Basis = PassengerVis.FaceBasis(
                    toCar.LengthSquared() > 1e-4f ? toCar : Vector2.Zero);
                GD.Print($"[taxi-pax] пассажир ждёт у точки посадки " +
                         $"(заказ №{cur.Id})");
            }
            if (cur is { State: TaxiRideState.Aboard } && _taxiPaxSeated == null)
            {
                _taxiPaxStanding?.QueueFree();
                _taxiPaxStanding = null;
                if (agent.InCar && agent.Car?.Root != null)
                {
                    _taxiPaxSeated = PassengerVis.Make(cur.Id % 4, true);
                    agent.Car.Root.AddChild(_taxiPaxSeated);
                    _taxiPaxSeated.Position = PassengerVis.CarSeat;
                    GD.Print("[taxi-pax] пассажир в кабине (3D) — к адресу");
                }
            }
            if (cur == null && (_taxiPaxStanding != null || _taxiPaxSeated != null))
            {
                ClearTaxiPax();
                GD.Print("[taxi-pax] пассажир вышел (3D-модель снята)");
            }
        }

        private void ClearTaxiPax()
        {
            _taxiPaxStanding?.QueueFree();
            _taxiPaxStanding = null;
            _taxiPaxSeated?.QueueFree();
            _taxiPaxSeated = null;
        }

        /// <summary>Ф17.19: вошедшие пассажиры автобусника видны в салоне —
        /// до PaxMaxVisible у окон (§4.5 «толпа — читаемый сигнал водителю»).
        /// Меш parenting к Root автобуса — едут вместе с ним.</summary>
        private void StepBusPax(PlayerAgentNode agent, BusShift sh)
        {
            // после закрытия смены салон пуст (EndShift → Active=false)
            int want = sh.Active ? PassengerVis.VisiblePax(sh.Boarded) : 0;
            while (_busPax.Count < want && agent.Bus?.Root != null)
            {
                var p = PassengerVis.Make((_busPax.Count * 3 + 1) % 4, false);
                agent.Bus.Root.AddChild(p);
                p.Basis = PassengerVis.FaceBasis(Vector2.Zero);   // лицом вперёд
                p.Position = PassengerVis.BusSlot(_busPax.Count);
                _busPax.Add(p);
                if (_busPax.Count == 1)
                    GD.Print("[bus-pax] пассажиры видны в салоне (3D, до 6)");
            }
            while (_busPax.Count > want)
            {
                _busPax[^1].QueueFree();
                _busPax.RemoveAt(_busPax.Count - 1);
            }
        }

        private void ClearBusPax()
        {
            foreach (var p in _busPax) p.QueueFree();
            _busPax.Clear();
        }

        /// <summary>Автопилот демо (GOR_BUS_DEMO=1): следование по пути
        /// линии — цель 16 м вперёд, тормоз у следующей остановки, раннее
        /// прибытие — ожидание окна расписания.</summary>
        private (bool W, bool S, bool A, bool D) BusAutopilotInput(
            PlayerBus bus)
        {
            if (_busJobLine == null) return (false, false, false, false);
            var path = _busJobLine.Bus.Path;
            if (_busPathSamples == null)
            {
                int n = Math.Max(8, (int)(path.TotalLen / 8f));
                _busPathSamples = new Vector3[n];
                _busSampleCum = new float[n];
                for (int i = 0; i < n; i++)
                {
                    _busSampleCum[i] = i * 8f;
                    _busPathSamples[i] = SamplePath(path, i * 8f, false,
                        out _, 0f);
                }
            }
            if (_busShift is not { Active: true })
                return (false, true, false, false);   // смена закрыта — стой
            // монотонная проекция: цель только впереди по маршруту —
            // иначе на срезе/за терминалом проекция замирает и автобус
            // уходит за карту (runaway v0.102-wip)
            int bi = _busProjMax;
            float bdist = float.MaxValue;
            for (int i = _busProjMax; i < _busPathSamples.Length; i++)
            {
                float d = new Vector2(_busPathSamples[i].X, _busPathSamples[i].Z)
                    .DistanceTo(bus.Pos);
                if (d < bdist) { bdist = d; bi = i; }
            }
            if (bi > _busProjMax) _busProjMax = bi;
            // look-ahead ≥ 3 с пути (радиус v/ω ≈ 8 м), без wrap за конец
            float ahead = MathF.Min(
                _busSampleCum[bi] + MathF.Max(16f, MathF.Abs(bus.Speed) * 3f),
                path.TotalLen - 1f);
            var tgt = SamplePath(path, ahead, false, out _, 0f);
            var dir = new Vector2(tgt.X, tgt.Z) - bus.Pos;
            if (dir.LengthSquared() < 0.01f) return (false, false, false, false);
            dir /= dir.Length();
            var f = bus.ForwardXZ();
            // Godot-yaw: +h — влево; dir слева от курса ⇒ fz·dx − fx·dz > 0
            float cross = f.Y * dir.X - f.X * dir.Y;
            bool a = cross > 0.08f, dTurn = cross < -0.08f;
            // в заметном повороте газ сбрасываем — точнее следование дуге;
            // но поворот только на ходу (PlayerBus) — на малой скорости ползём
            bool w = MathF.Abs(cross) < 0.25f || MathF.Abs(bus.Speed) < 2f;
            bool s = false;
            if (_busShift is { Active: true } sh &&
                sh.NextStopIdx < sh.Stops.Count)
            {
                var sp = sh.Stops[sh.NextStopIdx].Pos;
                float dStop = new Vector2(sp.X, sp.Z).DistanceTo(bus.Pos);
                // расписание 6.5 м/с: не спринтуем вдали от остановки,
                // тормозим у неё (22 м) до остановки полностью
                if (dStop > 250f && MathF.Abs(bus.Speed) > 9f) w = false;
                if (dStop < 22f && MathF.Abs(bus.Speed) > 0.6f)
                {
                    s = true; w = false;
                }
                // приехали раньше окна — держим на остановке до плана
                // (иначе «ползание к цели» увозит с остановки до открытия)
                if (dStop < 20f && _hoursAbs <
                    sh.Stops[sh.NextStopIdx].PlannedHours -
                    BusShiftSim.EarlyToleranceHours)
                {
                    s = true; w = false;
                }
            }
            return (w, s, a, dTurn);
        }

        /// <summary>Игровые часы → HH:MM (расписание на HUD).</summary>
        private static string FmtClock(double h)
        {
            var t = System.TimeSpan.FromHours(h % 24.0);
            return $"{(int)t.TotalHours:D2}:{t.Minutes:D2}";
        }

        private int SpawnVehicles(List<TrafficPath> allPaths, TrafficKind kind,
            int maxCount, Color[] palette, bool night, string nodeName, double tod = 12.0)
        {
            if (maxCount <= 0 || allPaths == null) return 0;
            var paths = new List<TrafficPath>();
            float totalLen = 0f;
            foreach (var p in allPaths)
            {
                if (p.Kind == kind)
                {
                    paths.Add(p);
                    totalLen += p.TotalLen;
                }
            }
            if (paths.Count == 0 || totalLen < 1f) return 0;

            // Ф17.9 (v0.94): спрос §9.1 — плотность потока (spacing / спрос):
            // пик 08:00 → 34 м (больше машин), ночь → 96 м (меньше)
            float avgSpacing = kind switch
            {
                TrafficKind.Car => 48f / MathF.Max(0.4f, EconomySim.TrafficDemand(tod)),
                TrafficKind.Tram => 110f,
                // Ф17.22: катера «по расписанию» — spacing = интервал × ход;
                // ночь (интервал 0) — прогулки не выходят (§13.1)
                TrafficKind.RiverBoat => RiverTransitSim.SpawnSpacing(tod),
                _ => 180f,
            };
            if (avgSpacing <= 0f) return 0;
            int count = Math.Clamp((int)(totalLen / avgSpacing), 1, maxCount);

            // Сортируем длинные магистрали первыми для равномерного покрытия.
            paths.Sort((a, b) => b.TotalLen.CompareTo(a.TotalLen));
            var states = new List<VehicleState>(count);
            for (int i = 0; i < count; i++)
            {
                var path = paths[i % paths.Count];
                uint h = (uint)((i * 2654435761u) ^ ((uint)kind * 97u));
                float frac = ((h & 0xFFFF) / 65536f);
                bool rev = !path.OneWay && ((h >> 16) & 1) == 1;
                float speedScale = 0.88f + ((h >> 17) & 31) / 31f * 0.24f;
                float[] laneArr = rev ? path.BackwardLanes : path.ForwardLanes;
                int laneIdx = laneArr is { Length: > 0 } ? (int)((h >> 22) % (uint)laneArr.Length) : 0;
                float laneOff = laneArr is { Length: > 0 } ? laneArr[laneIdx] : path.LaneOffset;
                float spd = path.SpeedMps * speedScale;
                states.Add(new VehicleState
                {
                    Path = path,
                    Dist = frac * path.TotalLen,
                    Dir = rev ? -1f : 1f,
                    Speed = spd,
                    CurSpeed = spd,
                    LaneIdx = laneIdx,
                    CurLaneOffset = laneOff,
                    TargetLaneOffset = laneOff,
                    Color = palette[h % (uint)palette.Length],
                });
            }

            var mesh = GetVehicleMesh(kind, night);
            if (mesh == null) return 0;

            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = true,
                Mesh = mesh,
                InstanceCount = states.Count,
            };
            for (int i = 0; i < states.Count; i++)
                mm.SetInstanceColor(i, states[i].Color);

            AddChild(new MultiMeshInstance3D
            {
                Name = nodeName,
                Multimesh = mm,
                VisibilityRangeEnd = kind == TrafficKind.Car ? 950f : 1500f,
            });
            _groups.Add((mm, states));
            return states.Count;
        }

        /// <summary>Ф17.2: построить граф из исходных сегментов и расставить
        /// сим-машины по звеньям (детерминированный сид города).</summary>
        private void InitSimCars(OsmMeshBuilder.Result res, int carCount)
        {
            Graph = RoadGraph.Build(res.TrafficSegmentsRaw,
                res.TrafficSignalNodes, res.TrafficStopNodes, res.Restrictions);
            if (Graph.Links.Count == 0)
            {
                GD.Print("[traffic-sim] граф пуст — машины остаются в старом цикле");
                return;
            }
            _simCars = new List<CarSimState>(carCount);
            uint seed = 20261209u;
            for (int i = 0; i < carCount; i++)
            {
                seed = seed * 1664525u + 1013904223u;
                var st = new CarSimState { Rng = seed };
                st.Driver = 0.85f + (st.Rng >> 9) / 8388608f * 0.3f; // 0.85–1.15
                Respawn(st, Graph, _simCars);
                _simCars.Add(st);
            }
            // привязка к слотам группы машин (порядок SpawnVehicles)
            var carGroup = _groups.Find(g2 => g2.States.Count > 0 &&
                g2.States[0].Path.Kind == TrafficKind.Car);
            if (carGroup.States != null)
                for (int i = 0; i < carGroup.States.Count && i < _simCars.Count; i++)
                    _simByState[carGroup.States[i]] = _simCars[i];
            GD.Print($"[traffic-sim] v1: узлов {Graph.Junctions.Count} " +
                     $"(сигнальных {CountSignalized()}), звеньев {Graph.Links.Count}, " +
                     $"запретов манёвров {Graph.ForbiddenTurns}, машин {_simCars.Count}");
        }

        private int CountSignalized()
        {
            int n = 0;
            foreach (var j in Graph.Junctions) if (j.Signalized) n++;
            return n;
        }

        public override void _Process(double delta) => Step((float)delta);

        public void Step(float dt)
        {
            StepSave(dt);   // Ф17.11 (v0.96): сейв из живого Step города
            _time += dt;

            // Ф17.2: TrafficSim v1 — шаг машин по графу (с масштабом времени)
            if (_simCars != null)
            {
                float simDt = MathF.Min(dt * _simScale, 6.0f); // защита шага
                _simTime += simDt;
                foreach (var sim in _simCars)
                    StepCarSim(simDt, sim, _simCars, Graph, _simTime);
            }

            foreach (var (mm, states) in _groups)
            {
                for (int i = 0; i < states.Count; i++)
                {
                    var st = states[i];
                    // Ф17.2: машина в симуляции v1 — трансформ из графа,
                    // старый цикл (пути/фазы) остаётся для ОТ (автобус/трамвай)
                    if (_simByState.TryGetValue(st, out var sim))
                    {
                        mm.SetInstanceTransform(i,
                            new Transform3D(BuildVehicleBasis(sim.Fwd), sim.Pos));
                        continue;
                    }
                    // Ф16.8: плавное перестроение по turn:lanes ближе к концу маршрута
                    if (st.Path.Kind == TrafficKind.Car && !string.IsNullOrEmpty(st.Path.TurnLanes) &&
                        st.Dist > st.Path.TotalLen * 0.78f && st.Dir > 0f &&
                        st.Path.ForwardLanes is { Length: >= 2 } fl)
                    {
                        int targetLane = st.Path.TurnLanes.Contains("right") ? fl.Length - 1
                            : st.Path.TurnLanes.Contains("left") ? 0 : st.LaneIdx;
                        st.TargetLaneOffset = fl[Math.Clamp(targetLane, 0, fl.Length - 1)];
                    }
                    st.CurLaneOffset = Mathf.Lerp(st.CurLaneOffset, st.TargetLaneOffset,
                        Math.Clamp(dt * 2.5f, 0f, 1f));

                    // Ф16.8: проверка дистанции до впереди идущего транспорта в той же полосе
                    // Ф17.7: погода — торможение +30 % в дождь, −40 % в туман (GDD §9.2)
                    // Ф17.14: затор ДТП — ×0.5 на сегменте (диссипация 20 мин)
                    float jam98 = _pathIdx != null && _pathIdx.TryGetValue(st.Path, out int pi98)
                        ? TrafficJamSim.SlowFactor(pi98) : 1f;
                    float desiredSpeed = st.Speed * WeatherSim.SpeedFactor(_weatherCur) * jam98;
                    for (int j = 0; j < states.Count; j++)
                    {
                        if (j == i) continue;
                        var other = states[j];
                        if (other.Path != st.Path || other.Dir != st.Dir || other.LaneIdx != st.LaneIdx)
                            continue;
                        float gap = st.Dir > 0f
                            ? (other.Dist - st.Dist + st.Path.TotalLen) % st.Path.TotalLen
                            : (st.Dist - other.Dist + st.Path.TotalLen) % st.Path.TotalLen;
                        if (gap > 0.1f && gap < 10.5f)
                        {
                            desiredSpeed = MathF.Min(desiredSpeed, other.CurSpeed * 0.6f);
                            if (gap < 6.5f) desiredSpeed = 0f;
                        }
                    }

                    if (st.DwellTimer > 0f)
                    {
                        st.DwellTimer = MathF.Max(0f, st.DwellTimer - dt);
                        st.CurSpeed = 0f;
                    }
                    else
                    {
                        st.CurSpeed = Mathf.Lerp(st.CurSpeed, desiredSpeed, Math.Clamp(dt * 4f, 0f, 1f));
                        float prevDist = st.Dist;
                        st.Dist += st.Dir * st.CurSpeed * dt;
                        if (st.Path.StopDists is { Length: > 0 } stops && st.Dir > 0f)
                        {
                            float targetStop = stops[st.NextStopIdx % stops.Length];
                            if (prevDist < targetStop && st.Dist >= targetStop)
                            {
                                st.Dist = targetStop;
                                // Ф17.22: пристань — стоянка дольше автобусной
                                st.DwellTimer = st.Path.Kind == TrafficKind.RiverBoat
                                    ? RiverTransitSim.DwellS : 6.0f;
                                st.CurSpeed = 0f;
                                st.NextStopIdx = (st.NextStopIdx + 1) % stops.Length;
                            }
                        }
                        if (st.Path.SignalDists is { Length: > 0 } sigs && st.Dir > 0f)
                        {
                            float targetSig = sigs[st.NextSignalIdx % sigs.Length];
                            if (prevDist < targetSig && st.Dist >= targetSig)
                            {
                                st.NextSignalIdx = (st.NextSignalIdx + 1) % sigs.Length;
                                // Детерминированная фаза светофора/знака stop
                                if (((int)(_time * 0.25f + st.NextSignalIdx) % 3) == 0)
                                {
                                    st.Dist = targetSig;
                                    st.DwellTimer = 3.5f;
                                    st.CurSpeed = 0f;
                                }
                            }
                        }
                        if (st.Dist >= st.Path.TotalLen)
                        {
                            st.Dist -= st.Path.TotalLen;
                            st.NextStopIdx = 0;
                            st.NextSignalIdx = 0;
                        }
                        else if (st.Dist < 0f) st.Dist += st.Path.TotalLen;
                    }

                    Vector3 pos = SamplePath(st.Path, st.Dist, st.Dir < 0f,
                        out Vector3 fwd, st.CurLaneOffset);
                    Basis b = BuildVehicleBasis(fwd);
                    mm.SetInstanceTransform(i, new Transform3D(b, pos));
                }
            }

            // Ф17.2: метрики симуляции (GOR_TRAFFIC_METRICS=1, headless-приёмка
            // GDD §11.10: 10 игровых минут пика — блокировки/застывшие в лог)
            if (_simCars != null)
            {
                _metricTimer += dt;
                if (_metricTimer >= 10f)
                {
                    _metricTimer = 0f;
                    int stuck = 0;
                    float worst = 0f;
                    foreach (var sim in _simCars)
                    {
                        if (sim.StuckTime > 25f) stuck++;
                        worst = MathF.Max(worst, sim.StuckTime);
                    }
                    if (System.Environment.GetEnvironmentVariable(
                            "GOR_TRAFFIC_METRICS") == "1")
                        GD.Print($"[traffic-metrics] t_sim={_simTime:F0} с: " +
                                 $"машин {_simCars.Count}, блокировок >25 с: {stuck}, " +
                                 $"худшее ожидание {worst:F1} с, объездов заторов " +
                                 $"{DetoursTotal}");
                }
            }

            StepPedestrians(dt);
            StepResidents(dt);
            StepEms(dt);
            StepEconomy(dt);
            StepWeather(dt);
            StepInteraction(dt);
            StepTicker(dt);

            for (int i = 0; i < _wheels.Count; i++)
                _wheels[i].Rotation = new Vector3(0f, 0f, _time * 0.14f);

            for (int i = 0; i < _cranes.Count; i++)
            {
                var (pivot, phase) = _cranes[i];
                pivot.Rotation = new Vector3(0f,
                    MathF.Sin(_time * 0.18f + phase) * 0.55f, 0f);
            }

            for (int i = 0; i < _beacons.Count; i++)
            {
                var (light, bulb, phase, night) = _beacons[i];
                float pulse = 0.25f + 0.75f * (0.5f + 0.5f * MathF.Sin(_time * 2.6f + phase));
                light.LightEnergy = (night ? 7.5f : 1.0f) * pulse;
                if (bulb.MaterialOverride is StandardMaterial3D sm)
                    sm.EmissionEnergyMultiplier = (night ? 5.5f : 1.6f) * pulse;
            }
        }
    }
}
