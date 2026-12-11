using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// TrafficJamSim (Ф17.14 v0.99, GDD §6.5 + §13.2-сценарий 2): затор
/// от ДТП. Инцидент Crash перекрывает сегмент-путь: машины на этом
/// пути едут ×0.5, затор «рассасывается» за 20 игровых минут.
/// Чистые функции — самотест зовёт напрямую; LivingCity репортит ДТП
/// и приглушает скорость, метрики — в строке GOR_EMS_METRICS.
/// Физические объезды через граф манёвров — следующий v2-хвост.
/// </summary>
public static class TrafficJamSim
{
    /// <summary>«Затор рассасывается» 20 игровых минут (GDD §13.2).</summary>
    public const float DissipateMinutes = 20f;

    /// <summary>Множитель скорости на перекрытом сегменте (v1).</summary>
    public const float SlowFactorOnJam = 0.5f;

    public sealed class Jam
    {
        public int Id;
        public int PathId;
        public object LinkRef;        // линк графа манёвров (Ф17.15) или null
        public double StartHoursAbs;
        public bool Active = true;
    }

    public static readonly List<Jam> Jams = new();
    public static int JamsTotal;
    private static int _nextId;

    public static void ResetStats()
    {
        Jams.Clear(); JamsTotal = 0; _nextId = 0;
    }

    /// <summary>ДТП на пути — регистрация затора. LinkRef — линк графа
    /// манёвров (Ф17.15: объезды), null — только сегмент меш-трафика.</summary>
    public static Jam Report(int pathId, double hoursAbs, object linkRef = null)
    {
        var j = new Jam { Id = _nextId++, PathId = pathId,
            LinkRef = linkRef, StartHoursAbs = hoursAbs };
        Jams.Add(j);
        JamsTotal++;
        return j;
    }

    /// <summary>Диссипация: 20 игровых минут — затор рассосался.</summary>
    public static void Step(double hoursAbs)
    {
        foreach (var j in Jams)
            if (j.Active && hoursAbs - j.StartHoursAbs >= DissipateMinutes / 60.0)
                j.Active = false;
    }

    public static int ActiveCount
    {
        get { int n = 0; foreach (var j in Jams) if (j.Active) n++; return n; }
    }

    /// <summary>Множитель скорости на пути: ×0.5 в активном заторе, 1 — чисто.</summary>
    public static float SlowFactor(int pathId)
    {
        foreach (var j in Jams)
            if (j.Active && j.PathId == pathId) return SlowFactorOnJam;
        return 1f;
    }

    /// <summary>Ф17.15: линк графа манёвров в заторе? ×0.5 / 1.
    /// Сравнение по ссылке (LaneLink без Id, чистый C# — без Godot).</summary>
    public static float SlowFactorForLink(object link)
    {
        if (link == null) return 1f;
        foreach (var j in Jams)
            if (j.Active && ReferenceEquals(j.LinkRef, link)) return SlowFactorOnJam;
        return 1f;
    }

    public static bool IsLinkJammed(object link) => SlowFactorForLink(link) < 1f;

    /// <summary>Сколько игровых минут осталось до рассасывания.</summary>
    public static float MinutesLeft(Jam j, double hoursAbs) =>
        System.MathF.Max(0f, (float)(DissipateMinutes - (hoursAbs - j.StartHoursAbs) * 60.0));
}
