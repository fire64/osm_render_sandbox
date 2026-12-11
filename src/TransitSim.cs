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
}
