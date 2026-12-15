using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// TransitSim (Ф17.4 M3 v0.89, GDD §5.6): расписание ОТ (интервал 10–20 мин
/// день / 30 мин вечер), посадка/высадка пассажиров-жителей, оплата 2 ₡ с
/// профилем «заяц» (~5%). Чистые функции — самотест зовёт напрямую; связку
/// «автобус ↔ остановки ↔ жители» выполняет LivingCity (v0.88 слой).
/// </summary>
public static class TransitSim
{
    public const float FarePrice = 2f;   // ₡ с пассажира (GDD §5.6)
    public const int BusCapacity = 30;   // пассажиров в автобусе
    public const float FareEvaderShare = 0.05f; // ~5% «зайцев» (редкий профиль)

    // Накопительные счётчики приёмки
    public static int BoardedTotal, AlightedTotal, FaresPaid, FareEvaders;
    public static float FareRevenue;     // ₡

    public static void ResetStats()
    {
        BoardedTotal = 0; AlightedTotal = 0; FaresPaid = 0; FareEvaders = 0;
        FareRevenue = 0f;
        TransferTotal = 0;      // Ф17.32: пересадки через соседа
        ExitAddressTotal = 0;   // Ф17.34: высадки «у адреса»
    }

    /// <summary>Интервал расписания, игровых минут (GDD §9.1): 05–07 → 20,
    /// 07–09 и 17–19 → 10 (пик), 09–19 и 19–23 → 15, 23–05 → 30. Ф17.9:
    /// единый источник с EconomySim.TransitIntervalMin (меню остановки v0.93
    /// и метрики ОТ показывают одно значение).</summary>
    public static double HeadwayMinutes(double tod) =>
        EconomySim.TransitIntervalMin(tod);

    /// <summary>Двери открыты (автобус на остановке) и есть место?
    /// busDwellSq — квадрат расстояния автобус↔житель.</summary>
    public static bool TryBoard(Resident r, bool busDwelling, float busDwellSq,
        int onBoard)
    {
        if (!busDwelling || r.Phase != ResPhase.AtStop) return false;
        if (onBoard >= BusCapacity) return false;
        return busDwellSq < 12f * 12f;
    }

    /// <summary>Оплата при входе: ~5% зайцев без билета (счётчики).
    /// Возвращает true, если пассажир заплатил.</summary>
    public static bool PayFare(Resident r)
    {
        r.Rng = r.Rng * 1664525u + 1013904223u;
        bool evader = (r.Rng >> 20) % 20u == 0u; // ~5%
        if (evader) { FareEvaders++; return false; }
        FaresPaid++;
        FareRevenue += FarePrice;
        return true;
    }

    /// <summary>Лучшая остановка для высадки: в направлении движения от
    /// currentIdx (минимум один перегон), минимизирует пешую дорогу
    /// остановка→цель. Возвращает индекс или -1 (ехать смысла нет).</summary>
    public static int BestAlightStop(IList<int> stopNodes, PedGraph graph,
        int goalNode, int currentIdx)
    {
        if (stopNodes == null || stopNodes.Count < 2 || goalNode < 0 ||
            currentIdx < 0) return -1;
        var goal = graph.Nodes[goalNode];
        int n = stopNodes.Count;
        float curD = graph.Nodes[stopNodes[currentIdx % n]].DistanceTo(goal);
        int best = -1;
        float bestD = curD; // строго лучше текущей остановки
        for (int k = 1; k <= n; k++)
        {
            int idx = (currentIdx + k) % n;
            float d = graph.Nodes[stopNodes[idx]].DistanceTo(goal);
            if (d < bestD - 1f) { bestD = d; best = idx; }
        }
        return best;
    }

    // ---- Ф17.32 (v0.117): остановки ОТ v2 — соседи ----

    /// <summary>Счётчик пересадок через соседа (приёмка).</summary>
    public static int TransferTotal;

    /// <summary>Реестр остановок города: уникальные узлы-остановки, соседи
    /// (prev/next по каждой линии), перегоны-рёбра без направления с дедупом,
    /// список линий каждой остановки. Хаб — остановка с ≥2 линиями.</summary>
    public sealed class StopGraph
    {
        public List<int> Nodes = new();
        public Dictionary<int, int[]> Neighbors = new();
        public Dictionary<int, int[]> LinesOf = new();
        public List<(int A, int B)> Edges = new();
        public List<int[]> Lines = new();
        public int HubCount;
    }

    /// <summary>Построение реестра (чистая функция — самотест): из линий
    /// (упорядоченные узлы остановок) — соседи по перегонам, рёбра-перегоны
    /// с дедупом ((a,b) как (min,max)), LinesOf для пересадок. Кольцевой
    /// wrap не делается: автобус туда-обратно, last↔first — не перегон.</summary>
    public static StopGraph BuildStopGraph(IList<int[]> lineStops)
    {
        var g = new StopGraph();
        if (lineStops == null) return g;
        var seenNode = new HashSet<int>();
        var seenEdge = new HashSet<(int, int)>();
        for (int li = 0; li < lineStops.Count; li++)
        {
            var stops = lineStops[li];
            if (stops == null || stops.Length == 0) continue;
            g.Lines.Add((int[])stops.Clone());
            for (int i = 0; i < stops.Length; i++)
            {
                int node = stops[i];
                if (node < 0) continue;
                if (seenNode.Add(node))
                {
                    g.Nodes.Add(node);
                    g.Neighbors[node] = Array.Empty<int>();
                    g.LinesOf[node] = Array.Empty<int>();
                }
            }
        }
        foreach (var kv in g.Neighbors)
        {
            var nb = new List<int>();
            var seenNb = new HashSet<int>();
            var lines = new List<int>();
            for (int li = 0; li < g.Lines.Count; li++)
            {
                var stops = g.Lines[li];
                for (int i = 0; i < stops.Length; i++)
                {
                    if (stops[i] != kv.Key) continue;
                    lines.Add(li);
                    if (i > 0 && stops[i - 1] != kv.Key &&
                        seenNb.Add(stops[i - 1])) nb.Add(stops[i - 1]);
                    if (i + 1 < stops.Length && stops[i + 1] != kv.Key &&
                        seenNb.Add(stops[i + 1])) nb.Add(stops[i + 1]);
                }
            }
            g.Neighbors[kv.Key] = nb.ToArray();
            g.LinesOf[kv.Key] = lines.ToArray();
            if (lines.Count >= 2) g.HubCount++;
        }
        foreach (var stops in g.Lines)
            for (int i = 1; i < stops.Length; i++)
            {
                int a = stops[i - 1], b = stops[i];
                if (a < 0 || b < 0 || a == b) continue;
                var edge = a < b ? (a, b) : (b, a);
                if (seenEdge.Add(edge)) g.Edges.Add(edge);
            }
        return g;
    }

    // ---- Ф17.34 (v0.119): пассажиры ОТ v2 — выход «у адреса» ----

    /// <summary>«Последний перегон пешком по адресу» (§5.6): выходим,
    /// если от остановки до адресной точки цели ≤ 120 м.</summary>
    public const float AlightWalkMaxM = 120f;

    /// <summary>Счётчик высадок «у адреса» (приёмка).</summary>
    public static int ExitAddressTotal;

    /// <summary>Ф17.34: выход «у адреса» — лучшая остановка вперёд от
    /// посадки (минимум один перегон — сама посадка не кандидат,
    /// кольцевой wrap), пешком ≤ walkMax до адресной точки цели.
    /// Ничего ≤ порога → -1: пересадка через соседа (Ф17.32) живёт,
    /// новая попытка на следующем витке. Пешком — по прямой до адресной
    /// точки (узел цели; точки адресов домов между узлами — v3).
    /// Чистая функция — самотест.</summary>
    public static int ExitAddressStop(IList<Vector3> stopPos, Vector3 addr,
        int boardIdx, float walkMax = AlightWalkMaxM)
    {
        if (stopPos == null || stopPos.Count < 2 || boardIdx < 0 ||
            boardIdx >= stopPos.Count) return -1;
        int n = stopPos.Count;
        int best = -1;
        float bestD = float.MaxValue;
        for (int k = 1; k < n; k++)
        {
            int idx = (boardIdx + k) % n;
            float d = stopPos[idx].DistanceTo(addr);
            if (d <= walkMax && d < bestD) { bestD = d; best = idx; }
        }
        return best;
    }

    /// <summary>Пересадка через соседа (Ф17.32): BestAlightStop на текущей
    /// линии не нашёл выход, но сосед B текущей остановки обслуживается
    /// другой линией, у которой есть остановка впереди B, приближающая к
    /// цели. Возвращает лучший сосед (минимум дистанции узла B к цели)
    /// или -1. Чистая функция — самотест.</summary>
    public static int TransferViaNeighbor(StopGraph g, PedGraph ped,
        int curNode, int goalNode)
    {
        if (g == null || ped == null || curNode < 0 || goalNode < 0 ||
            !g.Neighbors.TryGetValue(curNode, out var nbs)) return -1;
        var goal = ped.Nodes[goalNode];
        int best = -1;
        float bestD = 0f;
        foreach (int b in nbs)
        {
            if (b < 0 || b >= ped.Nodes.Count ||
                !g.LinesOf.TryGetValue(b, out var lines)) continue;
            bool helpful = false;
            foreach (int li in lines)
            {
                if (li < 0 || li >= g.Lines.Count) continue;
                var stops = g.Lines[li];
                int idxB = -1;
                for (int i = 0; i < stops.Length; i++)
                    if (stops[i] == b) { idxB = i; break; }
                if (idxB >= 0 &&
                    BestAlightStop(stops, ped, goalNode, idxB) >= 0)
                {
                    helpful = true;
                    break;
                }
            }
            if (!helpful) continue;
            float d = ped.Nodes[b].DistanceTo(goal);
            if (best < 0 || d < bestD) { best = b; bestD = d; }
        }
        return best;
    }
}
