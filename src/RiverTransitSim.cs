using System;

/// <summary>
/// Ф17.22 (v0.107, GDD §5.6/§9.1/§13.1): речной транспорт v1 — прогулочные
/// катера по расписанию с остановками-пристанями (Ейск). Чистая логика
/// (без сцены) — самотест зовёт напрямую; движение катеров по полилиниям
/// waterway и стоянки у пристаней — TrafficSim (StopDists/DwellTimer).
/// Ночь 23–05 — прогулки не ходят (§13.1 «минимум»), вечер 19–23 — досуг
/// §9.1 (интервал короче), день 05–19 — обычный интервал (§5.6: синтез
/// 10–20 мин).
/// </summary>
public static class RiverTransitSim
{
    public const float SpeedMps = 6.5f;          // прогулочный ход
    public const float DwellS = 25f;             // стоянка у пристани
    public const float DayIntervalMin = 20f;     // §5.6: интервал-синтез 10–20
    public const float EveningIntervalMin = 15f; // §9.1: вечерний досуг 19–23
    public const float BerthSpacingM = 600f;     // пристань на ~600 м линии
    public const int MinBerths = 2, MaxBerths = 5;

    /// <summary>Число пристаней на линии: 1 на ~600 м, 2…5 (короткие
    /// прогулочные маршруты Ейска).</summary>
    public static int BerthCount(float totalLen) =>
        Math.Clamp((int)(totalLen / BerthSpacingM), MinBerths, MaxBerths);

    /// <summary>Пристани вдоль линии: равномерно, (i+0.5)/count·L —
    /// детерминировано, без совпадения с концами (катер не стоит «на
    /// повороте»). Дистанции по длине пути (м), возрастают.</summary>
    public static float[] PlaceBerths(float totalLen, int count)
    {
        if (totalLen < 1f || count <= 0) return null;
        var berths = new float[count];
        for (int i = 0; i < count; i++)
            berths[i] = (i + 0.5f) / count * totalLen;
        return berths;
    }

    /// <summary>Интервал линии (мин): день 20 (§5.6), вечер 19–23 — 15
    /// (§9.1 досуг/набережная), ночь 23–05 — 0 = не ходят (§13.1).</summary>
    public static float IntervalMin(double tod)
    {
        double h = ((tod % 24.0) + 24.0) % 24.0;
        if (h >= 23.0 || h < 5.0) return 0f;
        if (h >= 19.0) return EveningIntervalMin;
        return DayIntervalMin;
    }

    /// <summary>Ходят ли прогулки сейчас (ночь — простой у пристаней).</summary>
    public static bool ShouldRun(double tod) => IntervalMin(tod) > 0f;

    /// <summary>Время полного круга (мин): длина/скорость + стоянки.</summary>
    public static float CycleMinutes(float totalLen, int berths,
        float speedMps = SpeedMps) =>
        totalLen / MathF.Max(speedMps, 0.1f) / 60f +
        Math.Max(berths, 0) * DwellS / 60f;

    /// <summary>Катеров на линию «по расписанию»: круг / интервал (не
    /// меньше одного). Ночь (интервал 0) — 0.</summary>
    public static int BoatsOnLine(float totalLen, double tod)
    {
        float iv = IntervalMin(tod);
        if (iv <= 0f || totalLen < 1f) return 0;
        int boats = (int)MathF.Ceiling(
            CycleMinutes(totalLen, BerthCount(totalLen)) / iv);
        return Math.Max(boats, 1);
    }

    /// <summary>Средний пробег между катерами потока (м) — spacing для
    /// спавна: интервал × скорость. Ночь — 0 (не спавнить).</summary>
    public static float SpawnSpacing(double tod) =>
        IntervalMin(tod) * 60f * SpeedMps;
}
