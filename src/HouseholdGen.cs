using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// HouseholdGen (Ф17.3 M2 v0.88, GDD §4.3): жилые здания → домохозяйства →
/// жители-агенты на графе тротуаров. Квартиры = этажи × подъезды × 2
/// (подъезды v1 = 1 — упрощение, отмечено в журнале), 1–4 жителя на
/// домохозяйство; коэффициент репрезентации (GOR_CITY_REPR, по умолчанию 12)
/// — оценка населения для «новостей города». Детерминирован от сида города
/// (LCG, как TrafficSim v0.87).
/// </summary>
public static class HouseholdGen
{
    /// <summary>Генерация жителей из жилых сайтов и графа тротуаров.
    /// busStops — позиции bus_stop (узлы остановок на графе).</summary>
    public static List<Resident> Generate(
        List<OsmMeshBuilder.ResidentialSite> sites, PedGraph graph,
        List<Vector3> busStops, List<Vector3> schoolPois, uint seed, int maxResidents,
        double startHoursAbs, float startHourOfDay, int represCoeff,
        out int households, out int apartments, out int populationEstimate)
    {
        var residents = new List<Resident>();
        households = 0;
        apartments = 0;
        populationEstimate = 0;
        if (sites == null || sites.Count == 0 || graph.Nodes.Count == 0)
            return residents;

        // Узлы остановок (bus_stop → ближайший узел графа в 25 м), дедуп
        var stopNodes = new List<int>();
        var stopSet = new HashSet<int>();
        if (busStops != null)
            foreach (var bp in busStops)
            {
                int n = graph.NearestNode(bp);
                if (n >= 0 && graph.Nodes[n].DistanceTo(bp) < 25f &&
                    stopSet.Add(n))
                    stopNodes.Add(n);
            }

        // Ф17.15: узлы школ (POI amenity=school → ближайший узел графа в 60 м)
        var schoolNodes = new List<int>();
        if (schoolPois != null)
            foreach (var sp in schoolPois)
            {
                int n = graph.NearestNode(sp);
                if (n >= 0 && graph.Nodes[n].DistanceTo(sp) < 60f &&
                    !schoolNodes.Contains(n))
                    schoolNodes.Add(n);
            }

        uint rng = seed;
        foreach (var site in sites)
        {
            int apartmentsIn = Math.Min(site.Levels * 2, 24); // подъезды v1 = 1
            apartments += apartmentsIn;

            // Репрезентация: агент живёт не в каждом доме (дома без агентов
            // остаются «фоновой заселённостью» LOD-D)
            rng = rng * 1664525u + 1013904223u;
            if ((rng >> 8) % 8u != 0u) continue;

            int homeNode = graph.NearestNode(site.Center);
            if (homeNode < 0) continue;

            // Ф17.35: адресная точка дома — дверь (entrance=*), если найдена
            // и в 25 м от узла графа (перегон до двери короткий и безопасный);
            // иначе адрес = узел (поведение v0.119)
            Vector3 homeDoor = graph.Nodes[homeNode];
            if (site.AddressPos.HasValue)
            {
                var door35 = new Vector3(site.AddressPos.Value.X,
                    homeDoor.Y, site.AddressPos.Value.Z);
                if (homeDoor.DistanceTo(door35) <= 25f) homeDoor = door35;
            }

            households++;
            rng = rng * 1664525u + 1013904223u;
            int inHouse = 1 + (int)((rng >> 9) % 4u); // 1–4 жителя

            for (int k = 0; k < inHouse && residents.Count < maxResidents; k++)
            {
                rng = rng * 1664525u + 1013904223u;
                var r = new Resident
                {
                    Rng = rng,
                    Household = households,
                    HomeNode = homeNode,
                    HomePos = homeDoor,   // Ф17.35: адресная точка дома (дверь или узел)
                };
                r.Profile = ((rng >> 11) % 3u) switch
                {
                    0 => ResProfile.Neat,
                    1 => ResProfile.Hurry,
                    _ => ResProfile.Stroller,
                };
                r.Shift = ((rng >> 13) % 3u) switch
                {
                    0 => ResShift.Morning,
                    1 => ResShift.Day,
                    _ => ResShift.Night,
                };
                r.Speed = 1.05f + ((rng >> 15) & 31) / 31f * 0.5f;
                r.LateralOffset = 0.45f + ((rng >> 17) & 15) / 15f * 0.6f;

                // Остановка: ближайший узел bus_stop к дому (в 400 м), иначе
                // ближайший вообще; если остановок нет — узел ≥ 80 м от дома
                r.StopNode = PickStop(graph, homeNode, stopNodes, ref rng);
                // Работа: узел графа ≥ 300 м от дома (аттрактор v1)
                r.WorkNode = PickWork(graph, homeNode, r.StopNode, ref rng);
                r.WorkPos = graph.Nodes[r.WorkNode]; // Ф17.35: работа — узел (двери работы в v1 нет)
                // Ф17.15: ~25% — школьники; школа — ближайший узел к POI
                // amenity=school (случайный POI по Rng, детерминированно)
                r.IsStudent = (r.Rng >> 20 & 3u) == 0u;
                if (r.IsStudent && schoolNodes.Count > 0)
                    r.SchoolNode = schoolNodes[
                        (int)((r.Rng >> 22) % (uint)schoolNodes.Count)];

                double wakeHour = r.Shift switch
                {
                    ResShift.Morning => 6.2,
                    ResShift.Day => 7.5,
                    _ => 20.4,
                };
                double sleepHour = r.Shift == ResShift.Night ? 18.5 : 23.0;
                r.WakeAbs = startHoursAbs +
                    PedGraph.HoursUntil(startHoursAbs, wakeHour);
                r.SleepAbs = startHoursAbs +
                    PedGraph.HoursUntil(startHoursAbs, sleepHour);

                // Стартовая фаза по времени суток: утренний пик виден сразу
                // (утренние идут к остановкам, дневные уже на работе)
                double workEndHour = wakeHour + 8.0;
                if (startHourOfDay >= wakeHour && startHourOfDay < wakeHour + 1.6)
                {
                    r.Phase = ResPhase.Home;
                    r.WalkGoal = 0;
                    r.WaitTimer = 0.005 + (rng >> 10 & 63) / 63f * 0.12;
                    r.Track = $"home@{startHourOfDay:F1} ";
                }
                else if (startHourOfDay >= wakeHour + 1.6 &&
                         startHourOfDay < workEndHour && startHourOfDay < 22.0)
                {
                    r.Phase = ResPhase.Work;
                    r.WorkEndAbs = startHoursAbs +
                        PedGraph.HoursUntil(startHoursAbs, workEndHour);
                }

                // Ф17.35: старт у адресной точки — дома у двери дома,
                // работающие на узле работы (Work-фаза позицию не ведёт)
                r.Pos = r.Phase == ResPhase.Work ? r.WorkPos : homeDoor;
                residents.Add(r);
            }
        }

        // Оценка населения: квартиры × среднее 3 жителя × коэффициент
        populationEstimate = (int)(apartments * 3f * represCoeff);
        return residents;
    }

    private static int PickStop(PedGraph graph, int homeNode,
        List<int> stopNodes, ref uint rng)
    {
        if (stopNodes.Count == 0)
        {
            // без данных bus_stop: «условная остановка» — узел в 80–400 м
            var home = graph.Nodes[homeNode];
            for (int attempt = 0; attempt < 16; attempt++)
            {
                rng = rng * 1664525u + 1013904223u;
                int n = (int)((rng >> 8) % (uint)graph.Nodes.Count);
                float d = graph.Nodes[n].DistanceTo(home);
                if (d > 80f && d < 400f) return n;
            }
            return homeNode;
        }
        var hp = graph.Nodes[homeNode];
        int best = stopNodes[0];
        float bestD = float.MaxValue;
        foreach (int n in stopNodes)
        {
            float d = graph.Nodes[n].DistanceTo(hp);
            if (d < bestD) { bestD = d; best = n; }
        }
        return best;
    }

    private static int PickWork(PedGraph graph, int homeNode, int stopNode,
        ref uint rng)
    {
        var home = graph.Nodes[homeNode];
        for (int attempt = 0; attempt < 12; attempt++)
        {
            rng = rng * 1664525u + 1013904223u;
            int n = (int)((rng >> 8) % (uint)graph.Nodes.Count);
            if (n == homeNode || n == stopNode) continue;
            if (graph.Nodes[n].DistanceTo(home) >= 300f) return n;
        }
        // fallback: самый дальний из каждого 37-го узла
        int far = homeNode;
        float farD = -1f;
        for (int i = 0; i < graph.Nodes.Count; i += 37)
        {
            float d = graph.Nodes[i].DistanceTo(home);
            if (d > farD) { farD = d; far = i; }
        }
        return far;
    }
}
