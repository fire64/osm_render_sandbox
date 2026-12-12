using Godot;
using System.Collections.Generic;
using GodotOsmRender;

/// <summary>
/// Ф17.17 (v0.102, GDD §8.2/§9.1): смена «водитель автобуса» — реальный
/// маршрут по расписанию, «вовремя на остановках» → зарплата 55 ₡ + бонус.
/// План прибытия: путь от старта / 8 м/с (городская) + 10 с стоянки на
/// каждой предыдущей остановке. Опоздание — фактическое прибытие позже
/// плана + 60 с; досрочное — в допуске. Пассажиры в стоянку платят 2 ₡
/// в выручку автопарка (TransitSim, §9.1), не в кошелёк игрока.
/// Чистая логика — самотест зовёт напрямую.
/// </summary>
public sealed class BusStopPlan
{
    public Vector3 Pos;              // мировая точка остановки (на пути ОТ)
    public float PathDist;           // расстояние от старта маршрута, м
    public double PlannedHours;      // план прибытия (игровые часы)
    public double ActualHours = -1;  // факт (двери открыты)
    public bool Punctual;
}

public sealed class BusShift
{
    public bool Active;
    public double DepHours;          // отправление от первой остановки
    public List<BusStopPlan> Stops = new();
    public int NextStopIdx;          // следующая к обслуживанию
    public bool DoorsOpen;
    public double DoorsTimer;        // остаток стоянки, с
    public int Boarded;              // село за смену (у игрока)
    public int Served, PunctualCount;
}

public static class BusShiftSim
{
    public const float WageBase = 55f;      // §8.2: база смены автобусника
    public const float BonusPerStop = 10f;  // бонус за остановку вовремя
    public const float AvgSpeedMps = 6.5f;  // город с поворотами/остановками
    public const float DwellSec = 10f;      // стоянка на остановке
    // §9.1: 1 с реального = 1 игровая минута → игровой час = 60 с.
    // Окно «вовремя»: −30 с (0.5 ч) … +60 с (1.0 ч) игрового времени.
    public const double LateGraceHours = 60.0 / 60.0;
    public const double EarlyToleranceHours = 30.0 / 60.0;

    /// <summary>План прибытия: путь / оценка скорости → секунды реального
    /// времени → игровые часы (×1/60, §9.1) + стоянки предыдущих остановок.</summary>
    public static double PlanArrival(float distFromStartM, double depHours,
        int priorStops) =>
        depHours + distFromStartM / AvgSpeedMps / 60.0 +
        priorStops * DwellSec / 60.0;

    /// <summary>Смена по маршруту: stopDists — путь от старта до остановки
    /// (по polyline ОТ); первая остановка — терминал отправления.</summary>
    public static BusShift MakeShift(Vector3[] stopPos, float[] stopDists,
        double depHours)
    {
        var sh = new BusShift { Active = true, DepHours = depHours };
        for (int i = 0; i < stopPos.Length && i < stopDists.Length; i++)
            sh.Stops.Add(new BusStopPlan
            {
                Pos = stopPos[i],
                PathDist = stopDists[i],
                PlannedHours = PlanArrival(stopDists[i], depHours, i),
            });
        return sh;
    }

    /// <summary>Двери открыты на остановке — фиксируем факт и оценку.
    /// Повторно обслужить нельзя (возврат false).</summary>
    public static bool ServeStop(BusShift sh, int idx, double hours)
    {
        if (sh == null || !sh.Active || idx != sh.NextStopIdx ||
            idx < 0 || idx >= sh.Stops.Count) return false;
        var st = sh.Stops[idx];
        st.ActualHours = hours;
        st.Punctual = hours <= st.PlannedHours + LateGraceHours &&
                      hours >= st.PlannedHours - EarlyToleranceHours;
        sh.Served++;
        if (st.Punctual) sh.PunctualCount++;
        return true;
    }

    /// <summary>Пассажир входит в стоянку: 2 ₡ → выручка автопарка (§9.1).</summary>
    public static (int boarded, float fare) BoardOne(BusShift sh)
    {
        if (sh == null || !sh.DoorsOpen) return (0, 0f);
        sh.Boarded++;
        return (1, TransitSim.FarePrice);
    }

    /// <summary>Закрытие смены: база 55 ₡ + 10 ₡ за каждую остановку
    /// вовремя (§8.2). Повторный вызов — 0.</summary>
    public static float EndShift(BusShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return WageBase + BonusPerStop * sh.PunctualCount;
    }
}
