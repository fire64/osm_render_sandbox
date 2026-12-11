using System;

namespace GodotOsmRender;

/// <summary>
/// WeatherSim (Ф17.7 v0.92, GDD §9.2): сид-детерминированные фронты погоды —
/// блоками по 6 игровых часов hash(seed, block) → ясно 40% / облачно 25% /
/// дождь 20% / туман 15% (снег/гололёд — v2). Ручной оверрайд GOR_WEATHER
/// фиксирует состояние (приёмка кадров стабильна). Факторы §9.2 для симуляций:
/// скорость машин (торможение +30% дождь, −40% туман), пешеходы «спрятались»
/// (−10/30/40%), EMS-вызовы +30% в дождь, ДТП ×2. Такси спрос ×2 — фактор
/// без механики (динамические заказы — v2). Чистые функции — самотест зовёт
/// напрямую; привязка — LivingCity.StepWeather + Main.SetWeather.
/// </summary>
public static class WeatherSim
{
    /// <summary>Состояние погоды (совпадает с GfxEnvironment.WeatherPreset по смыслу).</summary>
    public enum WKind { Clear = 0, Overcast = 1, Rain = 2, Fog = 3 }

    public const float FrontHours = 6.0f;  // длительность фронта, игровых ч

    /// <summary>Разбор GOR_WEATHER (переиспользует правила GfxEnvironment).</summary>
    public static WKind Parse(string gorWeather) =>
        (WKind)GfxEnvironment.ParseWeatherPreset(gorWeather);

    /// <summary>Погода на момент hoursAbs: оверрайд сильнее фронта.</summary>
    public static WKind At(uint seed, double hoursAbs, string gorWeather)
    {
        string s = (gorWeather ?? "").Trim().ToLowerInvariant();
        if (s.Length > 0) return Parse(s);
        return Front(seed, hoursAbs);
    }

    /// <summary>Сид-детерминированный фронт по 6-часовому блоку (§9.2).</summary>
    public static WKind Front(uint seed, double hoursAbs)
    {
        int block = (int)Math.Floor(Math.Max(hoursAbs, 0.0) / FrontHours);
        uint h = seed ^ ((uint)block * 2654435761u);
        h ^= h >> 15;
        h *= 2246822519u;
        h ^= h >> 13;
        uint r = h % 100u;
        if (r < 40u) return WKind.Clear;
        if (r < 65u) return WKind.Overcast;
        if (r < 85u) return WKind.Rain;
        return WKind.Fog;
    }

    // --- Факторы GDD §9.2 ----------------------------------------------------

    /// <summary>Множитель скорости машин: ясно/облачно 1, дождь ×0.77
    /// (торможение +30%), туман ×0.6 (−40%).</summary>
    public static float SpeedFactor(WKind w) => w switch
    {
        WKind.Rain => 0.77f,
        WKind.Fog => 0.60f,
        _ => 1f,
    };

    /// <summary>Сколько процентов пешеходов «спрятались»: 0/10/30/40 %.</summary>
    public static float HiddenPct(WKind w) => w switch
    {
        WKind.Overcast => 10f,
        WKind.Rain => 30f,
        WKind.Fog => 40f,
        _ => 0f,
    };

    /// <summary>Спрос такси (GDD: дождь ×2; механика заказов — v2).</summary>
    public static float TaxiDemand(WKind w) => w == WKind.Rain ? 2f : 1f;

    /// <summary>Множитель частоты вызовов служб (дождь +30 %).</summary>
    public static float EmsCalls(WKind w) => w == WKind.Rain ? 1.3f : 1f;

    /// <summary>Множитель веса ДТП в событиях (дождь ×2).</summary>
    public static float AccidentMult(WKind w) => w == WKind.Rain ? 2f : 1f;

    public static string Ru(WKind w) => w switch
    {
        WKind.Clear => "ясно",
        WKind.Overcast => "облачно",
        WKind.Rain => "дождь",
        _ => "туман",
    };

    /// <summary>Скрыт ли пешеход с индексом i (детерминированно, без RNG:
    /// псевдоперемешивание индекса, сравнение с процентом скрытия).</summary>
    public static bool IsHidden(int index, WKind w)
    {
        uint x = (uint)index * 2654435761u;
        x ^= x >> 13;
        return x % 100u < (uint)(HiddenPct(w) + 0.5f);
    }
}
