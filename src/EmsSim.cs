using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// EmsSim (Ф17.5 M4 v0.90, GDD §5.8 + §6.6): события-инциденты, диспетчер
/// авто-112 (ближайший свободный юнит, детерминирован), статусы
/// Idle→Dispatched→OnScene→Returning, пожар с бонусом гидранта, розыск 0–3
/// (зайцы ОТ из TransitSim — звезда 1), ложный вызов — штраф 20 ₡.
/// Чистые функции — самотест зовёт напрямую; машины с мигалками — LivingCity
/// (car-пути, LOD-B: юнит едет по маршруту через место события).
/// </summary>
public static class EmsSim
{
    public enum UnitKind { Police = 0, Ambulance = 1, Firetruck = 2, Swat = 3, Tow = 4 }
    public enum UnitState { Idle, Dispatched, OnScene, Returning }
    public enum IncKind { Fire = 0, Fight = 1, Medical = 2, Crash = 3, Hoax = 4, Theft = 5 }

    public sealed class Unit
    {
        public int Id;
        public UnitKind Kind;
        public UnitState State = UnitState.Idle;
        public Vector3 Pos;           // опорная точка (для чистых тестов диспетчера)
        public int IncidentId = -1;
        public float SceneTimer;
        public float TravelTime;      // суммарное время в пути (метрика)
    }

    public sealed class Incident
    {
        public int Id;
        public IncKind Kind;
        public Vector3 Pos;
        public double Tod;            // игровые часы события
        public float HydrantDist = 999f; // гидрант рядом — бонус тушения ×1.5
        public bool Resolved;
        public int UnitsAssigned;
    }

    // --- счётчики приёмки -------------------------------------------------
    public static int EventsTotal, DispatchedTotal, ResolvedTotal, HoaxFines;
    public static float TravelSum; public static int TravelN; // ср. время в пути
    public static int PursuitsTotal, ArrestsTotal, FineMoney;  // розыск/задержания
    public static int WantedRegistry;                          // зайцы: звезда 1
    // Ф17.12 (v0.97, GDD §6.2): розыск 4–6 — конфискации, пропущенные часы
    public static int ConfiscationsTotal;
    public static float HoursSkipped;

    /// <summary>Текущий розыск 0–6 (в v1 — глобальный, у игрока будет личный).</summary>
    public static int WantedLevel;

    public static void ResetStats()
    {
        EventsTotal = 0; DispatchedTotal = 0; ResolvedTotal = 0; HoaxFines = 0;
        TravelSum = 0f; TravelN = 0;
        PursuitsTotal = 0; ArrestsTotal = 0; FineMoney = 0;
        ConfiscationsTotal = 0; HoursSkipped = 0f;
        WantedRegistry = 0; WantedLevel = 0;
        _hideTimer = 0f; _repainted = false;
        RainSlowdown = false;
    }

    public static void AddWanted(int stars) =>
        WantedLevel = Math.Clamp(WantedLevel + stars, 0, 6);

    // --- Ф17.12 (v0.97): лестница ответа §6.2, звёзды 4–6 -----------------

    /// <summary>Деэскалация: «скрылся из видимости N=30 с (×2 за каждые
    /// +1 звезду)» — 1★ 30 с … 6★ 960 с (GDD §6.2).</summary>
    public static float DesescalateSeconds(int stars) => 30f * MathF.Pow(2f, Math.Clamp(stars, 1, 6) - 1);

    /// <summary>Патрулей по звёздам (0–3 обычные, 4 «много юнитов»,
    /// 5–6 «максимум города» — GDD §6.2).</summary>
    public static int PoliceUnitsFor(int stars) => stars switch
    {
        >= 6 => 12, >= 5 => 8, >= 4 => 6, _ => 2,
    };

    /// <summary>Спецподразделение — тяжёлый юнит с 5★ («активное
    /// сопротивление» — GDD §6.2).</summary>
    public static int SwatUnitsFor(int stars) => stars switch
    {
        >= 6 => 4, >= 5 => 2, _ => 0,
    };

    /// <summary>Блок-посты: 4★ 2, 5★ 4, 6★ «полный блок» 6 (GDD §6.2).</summary>
    public static int BlockPostsFor(int stars) => stars switch
    {
        >= 6 => 6, >= 5 => 4, >= 4 => 2, _ => 0,
    };

    /// <summary>Ф17.29 (v0.114, §6.2 v3 «реальные машины»): юниты
    /// полиция/SWAT (мир города EmsUnit) в радиусе r от точки — участвуют
    /// в розыске игрока (окрик/задержание/видимость). Чистый хелпер —
    /// самотест; в рантайме минимальная дистанция берётся в StepWanted.</summary>
    public static int PoliceUnitsNear(
        System.Collections.Generic.List<Unit> units, Godot.Vector2 pos,
        float r)
    {
        int n = 0;
        if (units == null) return 0;
        foreach (var u in units)
            if ((u.Kind == UnitKind.Police || u.Kind == UnitKind.Swat) &&
                new Godot.Vector2(u.Pos.X, u.Pos.Z).DistanceTo(pos) <= r)
                n++;
        return n;
    }

    // Ф17.14 (v0.99, GDD §6.2): «смена цвета ТС (сервис перекраски)» —
    // уход от розыска: пока машина перекрашена, деэскалация вдвое быстрее
    private static bool _repainted;
    public static bool Repainted => _repainted;

    /// <summary>Перекраска ТС в сервисе: помогает скрыться — звёзды тают ×2.
    /// Сброс — по обнулению розыска (арест/деэскалация).</summary>
    public static void RepaintVehicle()
    {
        if (WantedLevel > 0) _repainted = true;
    }

    // Ф17.13 (v0.98, GDD §13.2-сценарий 2): «дождь замедлил — честное время»
    // — юниты в дождь тратят на 25 % больше времени в пути (ставит StepEms)
    public static bool RainSlowdown;

    private static float _hideTimer;

    /// <summary>Шаг деэскалации (GDD §6.2): пока нарушитель вне видимости
    /// копится таймер; по достижении DesescalateSeconds — звезда вниз.
    /// Видимость сбрасывает таймер. Сон дома (сброс до 0) — v2, игрока нет.</summary>
    public static void StepWanted(float dt, bool visible)
    {
        if (WantedLevel <= 0) { _hideTimer = 0f; return; }
        if (visible) { _hideTimer = 0f; return; }
        _hideTimer += dt;
        float need98 = DesescalateSeconds(WantedLevel) * (_repainted ? 0.5f : 1f);
        if (_hideTimer >= need98)
        {
            WantedLevel--;
            if (WantedLevel <= 0) _repainted = false;
            _hideTimer = 0f;
        }
    }

    /// <summary>Заяц ОТ (TransitSim.FareEvaders) — полиция регистрирует звезду 1,
    /// штраф 40 ₡ при задержании (GDD §6.6: «заяц» — мелкий криминал).</summary>
    public static void RegisterFareEvader()
    {
        WantedRegistry++;
        AddWanted(1);
    }

    /// <summary>Ложный вызов 112 без причины — штраф 20 ₡ (GDD §6.6).</summary>
    public static void HoaxCall() => HoaxFines++;

    /// <summary>Задержание после погони: шанс от звёзд (1→50%, 2→70%,
    /// 3–6→90/95%). При задержании — штраф 40 ₡ × звёзды (1–3) или
    /// 150 ₡ × звёзды (4–6, тяжёлый криминал — оценка, GDD цифру не задаёт);
    /// при 4–6 — конфискация угнанного и пропуск 2 игровых часов
    /// на участке (GDD §6.2 «задержание»), розыск сброшен.</summary>
    public static bool TryArrest(uint rng)
    {
        PursuitsTotal++;
        int p = WantedLevel switch { 1 => 50, 2 => 70, >= 4 => 95, _ => 90 };
        bool ok = (int)((rng >> 16) % 100u) < p;
        if (ok)
        {
            ArrestsTotal++;
            int stars = Math.Max(WantedLevel, 1);
            FineMoney += stars <= 3 ? 40 * stars : 150 * stars;
            if (WantedLevel >= 4)
            {
                ConfiscationsTotal++;
                HoursSkipped += 2f;
            }
            WantedLevel = 0;
            _hideTimer = 0f;
        }
        return ok;
    }

    /// <summary>Регистрация события авто-112.</summary>
    public static Incident Report(IncKind kind, Vector3 pos, double tod, int id)
    {
        EventsTotal++;
        return new Incident { Id = id, Kind = kind, Pos = pos, Tod = tod };
    }

    /// <summary>Сколько юнитов рода K нужно (GDD §6.6: пожар — 2 машины).</summary>
    public static int UnitsNeeded(IncKind kind) => kind == IncKind.Fire ? 2 : 1;

    /// <summary>Мульти-род §6.6 (Ф17.14 v0.99): состав юнитов инцидента.
    /// Пожар — 2 пожарные; ДТП — скорая + полиция + эвакуатор;
    /// драка/кража/ложный — один патруль (v1).</summary>
    public static List<(UnitKind kind, int count)> NeededKinds(IncKind kind) => kind switch
    {
        IncKind.Fire => new List<(UnitKind, int)> { (UnitKind.Firetruck, 2) },
        IncKind.Medical => new List<(UnitKind, int)> { (UnitKind.Ambulance, 1) },
        IncKind.Crash => new List<(UnitKind, int)>
        {
            (UnitKind.Ambulance, 1), (UnitKind.Police, 1), (UnitKind.Tow, 1),
        },
        _ => new List<(UnitKind, int)> { (UnitKind.Police, 1) },
    };

    public static UnitKind UnitFor(IncKind kind) => kind switch
    {
        IncKind.Fire => UnitKind.Firetruck,
        IncKind.Medical => UnitKind.Ambulance,
        _ => UnitKind.Police,   // Fight, Crash, Hoax, Theft (кража — §13.2-сценарий 3)
    };

    public static float SceneTime(IncKind kind) => kind switch
    {
        IncKind.Fire => 300f,     // тушение 5–10 игровых минут (GDD §6.6)
        IncKind.Crash => 240f,
        IncKind.Medical => 180f,
        IncKind.Fight => 120f,
        IncKind.Theft => 90f,     // кража из машины — осмотр, опрос свидетелей
        _ => 30f,                 // Hoax
    };

    /// <summary>Диспетчер: ближайшие свободные юниты нужного рода — по
    /// дистанции их текущей позиции до события; при равенстве — меньший Id
    /// (детерминизм). Юнит занимает событие и переходит в Dispatched.</summary>
    public static List<Unit> Dispatch(Incident inc, List<Unit> units,
        Func<Unit, Vector3> posOf)
    {
        var kind = UnitFor(inc.Kind);
        int need = UnitsNeeded(inc.Kind);
        var free = new List<Unit>();
        foreach (var u in units)
            if (u.Kind == kind && u.State == UnitState.Idle) free.Add(u);
        free.Sort((a, b) =>
        {
            int d = posOf(a).DistanceSquaredTo(inc.Pos)
                .CompareTo(posOf(b).DistanceSquaredTo(inc.Pos));
            return d != 0 ? d : a.Id.CompareTo(b.Id);
        });

        var sent = new List<Unit>();
        for (int i = 0; i < free.Count && sent.Count < need; i++)
        {
            var u = free[i];
            u.State = UnitState.Dispatched;
            u.IncidentId = inc.Id;
            u.SceneTimer = 0f;
            DispatchedTotal++;
            sent.Add(u);
        }
        if (sent.Count > 0) inc.UnitsAssigned = sent.Count;
        return sent;
    }

    /// <summary>Мульти-род диспетчеризация §6.6 (Ф17.14 v0.99): для каждого
    /// нужного рода — ближайшие свободные юниты (детерминизм как в Dispatch).
    /// Пожар ставит Resolved после первой отработавшей машины — как v1.</summary>
    public static List<Unit> DispatchAll(Incident inc, List<Unit> units,
        Func<Unit, Vector3> posOf)
    {
        var sent = new List<Unit>();
        foreach (var (kind, count) in NeededKinds(inc.Kind))
        {
            var free = new List<Unit>();
            foreach (var u in units)
                if (u.Kind == kind && u.State == UnitState.Idle) free.Add(u);
            free.Sort((a, b) =>
            {
                int d = posOf(a).DistanceSquaredTo(inc.Pos)
                    .CompareTo(posOf(b).DistanceSquaredTo(inc.Pos));
                return d != 0 ? d : a.Id.CompareTo(b.Id);
            });
            for (int i = 0; i < free.Count && i < count; i++)
            {
                var u = free[i];
                u.State = UnitState.Dispatched;
                u.IncidentId = inc.Id;
                u.SceneTimer = 0f;
                DispatchedTotal++;
                sent.Add(u);
            }
        }
        if (sent.Count > 0) inc.UnitsAssigned = sent.Count;
        return sent;
    }

    /// <summary>Шаг юнита по статусу. dist — текущее расстояние до события
    /// (считает LivingCity по позиции машины). Пожар: гидрант в 60 м ускоряет
    /// тушение ×1.5 (SceneTimer тает быстрее). Событие Resolved, когда все
    /// назначенные юниты отработали.</summary>
    public static void StepUnit(Unit u, Incident inc, float dt, float dist)
    {
        switch (u.State)
        {
            case UnitState.Dispatched:
                float dtc = dt * (RainSlowdown ? 1.25f : 1f);
                u.TravelTime += dtc;
                TravelSum += dtc; TravelN++;
                if (dist < 40f)
                {
                    u.State = UnitState.OnScene;
                    u.SceneTimer = SceneTime(inc.Kind);
                }
                break;
            case UnitState.OnScene:
                float rate = dt * (inc.HydrantDist < 60f ? 1.5f : 1f);
                u.SceneTimer -= rate;
                if (u.SceneTimer <= 0f)
                {
                    u.State = UnitState.Returning;
                    if (inc != null && !inc.Resolved && u.IncidentId == inc.Id)
                    {
                        inc.Resolved = true;
                        ResolvedTotal++;
                    }
                }
                break;
            case UnitState.Returning:
                if (dist > 200f) // вернулся на свой маршрут — снова патруль
                {
                    u.State = UnitState.Idle;
                    u.IncidentId = -1;
                }
                break;
        }
    }

    /// <summary>Интервал генерации событий, игровых минут (пик вечером — GDD §9.1).</summary>
    public static double NextEventDelay(double tod, uint rng)
    {
        uint r = (rng >> 8) % 100u;
        bool evening = tod >= 17.0 && tod < 23.0;
        return evening ? 15 + r * 0.3 : 40 + r * 0.8; // 15–45 / 40–120 мин
    }

    // ---- Ф17.33 (v0.118): свидетель зовёт полицию ----

    /// <summary>Вызов свидетеля сжимает ожидание патруля до ≤8 игровых
    /// мин (обычные события 40–120 днём, 15–45 вечером) — работает и при
    /// 0★: звонок с места драки в диспетчерскую важнее расписания.</summary>
    public const double WitnessCallDelayMin = 8.0;

    /// <summary>Задержка следующего события при вызове свидетеля:
    /// min(текущая, 8) — уже скорое событие не растягивается.
    /// Чистая функция — самотест.</summary>
    public static double WitnessCallDelay(double current) =>
        Math.Min(current, WitnessCallDelayMin);
}
