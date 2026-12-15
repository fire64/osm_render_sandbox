using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Граф тротуаров (Ф17.3 M2 v0.88, GDD §4.4): узлы — точки пешеходных путей
/// (квантование 2 м), рёбра — сегменты путей, переходы — узлы рядом с
/// highway=crossing/traffic_signals. Маршруты — Дейкстра по длине. Чистый
/// (без Godot-сцены) — самотест зовёт напрямую.
/// </summary>
public sealed class PedGraph
{
    public List<Vector3> Nodes = new();
    public List<(int A, int B, float Len)> Edges = new();
    public List<int>[] Adj = Array.Empty<List<int>>();
    public bool[] IsCrossing = Array.Empty<bool>();  // узел у перехода
    public bool[] Signalized = Array.Empty<bool>();  // у перехода есть светофор

    private const float Snap = 2f;          // квантование точек путей
    private const float CrossRadius = 7f;   // переход близко к узлу
    private const float SignalRadius = 16f; // светофор близко к переходу

    public static PedGraph Build(List<LivingCity.TrafficPath> paths,
        List<Vector3> crossings, List<Vector3> signals)
    {
        var g = new PedGraph();
        if (paths == null || paths.Count == 0) return g;

        var cell2node = new Dictionary<(int, int), int>();
        int NodeFor(Vector3 p)
        {
            var key = ((int)MathF.Floor(p.X / Snap), (int)MathF.Floor(p.Z / Snap));
            if (cell2node.TryGetValue(key, out int idx)) return idx;
            idx = g.Nodes.Count;
            g.Nodes.Add(p);
            cell2node[key] = idx;
            return idx;
        }

        var edgeSet = new HashSet<(int, int)>();
        foreach (var path in paths)
        {
            if (path.Points is not { Length: >= 2 }) continue;
            for (int i = 0; i < path.Points.Length - 1; i++)
            {
                int a = NodeFor(path.Points[i]);
                int b = NodeFor(path.Points[i + 1]);
                if (a == b) continue;
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!edgeSet.Add(key)) continue;
                g.Edges.Add((a, b, g.Nodes[a].DistanceTo(g.Nodes[b])));
            }
        }

        int n = g.Nodes.Count;
        g.Adj = new List<int>[n];
        for (int i = 0; i < n; i++) g.Adj[i] = new List<int>();
        foreach (var (a, b, _) in g.Edges)
        {
            g.Adj[a].Add(b);
            g.Adj[b].Add(a);
        }

        g.IsCrossing = new bool[n];
        g.Signalized = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (crossings != null)
                foreach (var c in crossings)
                    if (c.DistanceSquaredTo(g.Nodes[i]) < CrossRadius * CrossRadius)
                    { g.IsCrossing[i] = true; break; }
            if (g.IsCrossing[i] && signals != null)
                foreach (var s in signals)
                    if (s.DistanceSquaredTo(g.Nodes[i]) < SignalRadius * SignalRadius)
                    { g.Signalized[i] = true; break; }
        }
        return g;
    }

    /// <summary>Ближайший узел графа (линейный поиск).</summary>
    public int NearestNode(Vector3 p)
    {
        int best = -1;
        float bestSq = float.MaxValue;
        for (int i = 0; i < Nodes.Count; i++)
        {
            float sq = Nodes[i].DistanceSquaredTo(p);
            if (sq < bestSq) { bestSq = sq; best = i; }
        }
        return best;
    }

    /// <summary>Дейкстра: узлы маршрута от from до to (включительно) или null.</summary>
    public List<int> Route(int from, int to)
    {
        int n = Nodes.Count;
        if (from < 0 || to < 0 || from >= n || to >= n || from == to)
            return from == to ? new List<int> { from } : null;
        var dist = new float[n];
        var prev = new int[n];
        var done = new bool[n];
        for (int i = 0; i < n; i++) { dist[i] = float.MaxValue; prev[i] = -1; }
        dist[from] = 0f;
        for (; ; )
        {
            int u = -1;
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
                if (!done[i] && dist[i] < best) { best = dist[i]; u = i; }
            if (u < 0 || u == to) break;
            done[u] = true;
            foreach (int v in Adj[u])
            {
                if (done[v]) continue;
                float len = EdgeLen(u, v);
                if (dist[u] + len < dist[v])
                {
                    dist[v] = dist[u] + len;
                    prev[v] = u;
                }
            }
        }
        if (dist[to] >= float.MaxValue) return null;
        var route = new List<int>();
        for (int v = to; v >= 0; v = prev[v]) route.Add(v);
        route.Reverse();
        return route;
    }

    /// <summary>Длина ребра (для движения по маршруту).</summary>
    public float EdgeLen(int a, int b)
    {
        int keyA = Math.Min(a, b), keyB = Math.Max(a, b);
        foreach (var e in Edges)
            if (e.A == keyA && e.B == keyB) return e.Len;
        return 1f;
    }

    /// <summary>Минимальный положительный сдвиг часов до целевого часа суток.</summary>
    public static double HoursUntil(double hoursAbs, double hourOfDay)
    {
        double cur = hoursAbs % 24.0;
        double d = (hourOfDay - cur) % 24.0;
        if (d <= 0) d += 24.0;
        return d;
    }
}

// --- жители: FSM суточного цикла (GDD §4.2/§11.3) --------------------------

public enum ResPhase { Sleep, Home, Walk, AtStop, OnBus, Work, AtSchool }
public enum ResProfile { Neat, Hurry, Stroller }   // аккуратист/спешка/гуляка
public enum ResShift { Morning, Day, Night }        // 06–14 / 14–22 / 22–06

/// <summary>Житель-агент (LOD-B): дом/остановка/работа на графе тротуаров,
/// профиль, смена, лог-трек приёмки. Механика — без Godot-сцены.</summary>
public sealed class Resident
{
    public int Household;
    public ResProfile Profile;
    public ResShift Shift;
    public int HomeNode = -1, StopNode = -1, WorkNode = -1;
    public ResPhase Phase = ResPhase.Sleep;
    public uint Rng;

    public List<int> Route;           // узлы маршрута (текущая прогулка)
    public int RouteIdx;
    public float EdgeT;               // пройдено по текущему ребру, м
    public int WalkGoal;              // 0 = остановка, 1 = работа, 2 = домой,
                                      // 3 = школа (Ф17.15: школьные маршруты)

    public Vector3 Pos, Fwd = Vector3.Forward;
    public float Speed = 1.2f;        // м/с (реальное время кадра)
    public double WakeAbs;            // подъём (абсолютные часы города)
    public double SleepAbs;           // отбой
    public double WorkEndAbs;         // конец смены
    public float Wallet;              // кошелёк ₡ (M5, GDD §8.1: кошельки-числа)
    public int LunchPaid = -1;        // день последнего обеда (-1 — не обедал)
    public double WaitTimer;          // ожидание (игровые часы)

    // Ф17.15 (v0.100, GDD §13.2-С1 «у школы толпа»): школьные маршруты
    public bool IsStudent;            // ~25% жителей — школьники
    public int SchoolNode = -1;       // узел графа у школы (или -1 — школ нет)
    public double SchoolEndAbs;       // конец уроков (абсолютные часы)

    public int VisVariant, VisIdx;    // слот в MultiMesh-группе
    public string Track = "";         // трек приёмки «дом → остановка → работа → дом»
    public float LateralOffset;       // боковой сдвиг от оси тротуара
    public float PanicT;              // Ф17.31: паника (реальные сек; 0 — спокойна)
    public int TransferNode = -1;     // Ф17.32: сосед-остановка после пересадки

    // Поездка в ОТ (Ф17.4 M3): LivingCity управляет позицией и высадкой
    public object BusRef;             // VehicleState автобуса (без типа — чистота PedSim)
    public Vector3 SeatOffset;        // сидячее место относительно автобуса
    public int BoardedIdx = -1;       // индекс остановки посадки на маршруте

    // Ф17.35 (v0.120, §5.6 «адреса v3»): адресные точки и доводка до двери
    public Vector3 HomePos, WorkPos;  // адресные точки (двери; без двери = узел)
    public Vector3? DoorLegTo;        // доводка до двери после маршрута (null — нет)

    private const double ShiftLen = 8.0; // длительность смены, игровых часов

    /// <summary>Профиль → домашние дела в игровых часах.</summary>
    public float WaitHours(ResProfile p) => p switch
    {
        ResProfile.Hurry => 0.02f + (Rng >> 8 & 31) / 31f * 0.03f,   // 1.2–2.7 мин
        ResProfile.Neat => 0.05f + (Rng >> 8 & 31) / 31f * 0.07f,    // 3–7 мин
        _ => 0.08f + (Rng >> 8 & 31) / 31f * 0.15f,                  // 5–14 мин
    };

    /// <summary>Часы суток для трека (0–24).</summary>
    public double Tod(double hoursAbs) => hoursAbs % 24.0;
}

/// <summary>
/// Шаг жителя (чистая функция): FSM «сплю → дома → в пути → на остановке →
/// на работе → домой». hoursAbs — монотонные часы города (с дельтой от неба);
/// таймеры идут в игровых часах (согласовано с небом/HUD), движение — в
/// реальных секундах кадра. mustWait(узел) — переход закрыт (подставляет
/// LivingCity: общая фаза с авто / машины в 8 м).
/// </summary>
public static class PedSim
{
    private const double ShiftLen = 8.0; // длительность смены, игровых часов

    // Накопительные счётчики приёмки («пик виден» количественно)
    public static int ArrivedStops, ArrivedWork, ArrivedHome, CrossingWaits;
    public static int ArrivedSchool;   // Ф17.15: пришло в школу
    public static int PanicWaves;      // Ф17.31: волн паники (удары игрока)
    public static int PanicCalls;      // Ф17.33: вызовов полиции свидетелем

    /// <summary>Ф17.31: скорость убегающего в панике жителя (м/с).</summary>
    public const float PanicSpeed = 2.6f;

    /// <summary>Ф17.31 (v0.116, §6.2 «удар»): толчок/удар — касание ближе
    /// 1.4 м на ходу; нижний порог 2 м/с (шаг мимо не считается), верхний
    /// 8 м/с (быстрее человека бегут только телепорты/arrest-сдвиги).
    /// Чистая функция — самотест.</summary>
    public static bool IsHitPush(float distM, float playerSpeedMps)
        => distM < 1.4f && playerSpeedMps > 2f && playerSpeedMps < 8f;

    // Ф17.34 (v0.119, §5.6): пассажиры ОТ v2 — сидящие позы в автобусах
    /// <summary>Наклон сидящего корпуса вперёд по ходу (рад ≈ 10°).</summary>
    public const float SeatPitch = 0.18f;
    /// <summary>Присед пассажира на сиденье, м (рендер опускает на SeatDrop).</summary>
    public const float SeatDrop = 0.35f;

    /// <summary>Ф17.34: сидячая поза пассажира в автобусе (чистая функция —
    /// самотест): ортонормальный базис автобуса, корпус наклонён вперёд
    /// по ходу — Up поворачивается к fwd на SeatPitch; горизонтальный fwd
    /// сохраняется, det &gt; 0 (поворот, не отражение), нулевой fwd →
    /// дефолт Forward. Конвенция транспорта как у BuildVehicleBasis:
    /// локальная ось -Z направлена по движению.</summary>
    public static Basis SeatPose(Vector3 busFwd)
    {
        Vector3 fwd = busFwd.LengthSquared() > 1e-6f
            ? new Vector3(busFwd.X, 0f, busFwd.Z).Normalized()
            : Vector3.Forward;
        // Up поворачивается к fwd на SeatPitch (fwd горизонтален →
        // |up| = √(cos²+sin²) = 1 — базис уже ортонормальный)
        Vector3 up = Vector3.Up * MathF.Cos(SeatPitch) + fwd * MathF.Sin(SeatPitch);
        Vector3 zAxis = -fwd;
        Vector3 xAxis = up.Cross(zAxis).Normalized();
        return new Basis(xAxis, up, zAxis);
    }

    /// <summary>Ф17.35: шаг доводки до адресной точки (двери) — прямая вне
    /// графа, без ожиданий переходов; длина шага speed*dt, при overshoot —
    /// точно в дверь. Чистая функция — самотест.</summary>
    public static Vector3 StepDoorLeg(Vector3 pos, Vector3 door, float dt,
        float speed = 1.2f)
    {
        var to = door - pos;
        float len = to.Length();
        if (len <= MathF.Max(speed * dt, 1e-5f)) return door;
        return pos + to * (speed * dt / len);
    }

    /// <summary>Ф17.31: паника — жертва бежит victimT секунд, свидетели
    /// в радиусе (15 м) — witnessT. Возвращает число запаниковавших.
    /// Ф17.33: если кроме жертвы кто-то видел (n ≥ 2) — «старший
    /// свидетель» звонит в полицию (PanicCalls++, один звонок на волну).
    /// Чистая функция — самотест.</summary>
    public static int PanicSpread(System.Collections.Generic.List<Resident> all,
        Resident victim, float radius, float victimT, float witnessT)
    {
        if (all == null || victim == null) return 0;
        int n = 0;
        var vp = new Godot.Vector2(victim.Pos.X, victim.Pos.Z);
        foreach (var r in all)
        {
            if (r == null) continue;
            if (ReferenceEquals(r, victim))
            {
                r.PanicT = victimT;
                n++;
            }
            else if (new Godot.Vector2(r.Pos.X, r.Pos.Z).DistanceTo(vp)
                < radius)
            {
                r.PanicT = witnessT;
                n++;
            }
        }
        if (n >= 2) PanicCalls++;   // Ф17.33: был свидетель → вызов
        return n;
    }

    public static void ResetStats()
    {
        ArrivedStops = 0; ArrivedWork = 0; ArrivedHome = 0; CrossingWaits = 0;
        ArrivedSchool = 0;
        PanicCalls = 0;   // Ф17.33: вызовы свидетелей
    }

    // Ф17.14 (v0.99, GDD §13.2-сценарий 1): «у школы толпа» и «дворы
    // пустеют». Чистые факторы от времени и дня (0 = понедельник);
    // в v1 видны в метриках города, применение к фазовой машине
    // (школьные маршруты жителей) — следующий v2-хвост.
    public static int WeekdayFromHours(double hoursAbs) => (int)(hoursAbs / 24.0) % 7;

    /// <summary>Толпа у школы: будни 07:30–08:30 ×1.4.</summary>
    public static float SchoolFactor(double tod, int weekday) =>
        weekday < 5 && tod >= 7.5 && tod < 8.5 ? 1.4f : 1.0f;

    /// <summary>Дворы пустеют: будни 07:00–09:00 ×0.6 (машины уехали).</summary>
    public static float YardFactor(double tod, int weekday) =>
        weekday < 5 && tod >= 7.0 && tod < 9.0 ? 0.6f : 1.0f;

    public static void StepResident(float dt, double dtHours, Resident r,
        PedGraph graph, double hoursAbs, Func<int, bool> mustWait)
    {
        if (r.PanicT > 0f) r.PanicT -= dt;   // Ф17.31: таймер паники (сек)
        switch (r.Phase)
        {
            case ResPhase.Sleep:
                if (hoursAbs >= r.WakeAbs)
                {
                    r.Phase = ResPhase.Home;
                    r.WalkGoal = 0;
                    r.Rng = r.Rng * 1664525u + 1013904223u;
                    r.WaitTimer = r.WaitHours(r.Profile);
                    r.Track += $"home@{r.Tod(hoursAbs):F1} ";
                }
                break;

            case ResPhase.Home:
                r.WaitTimer -= dtHours;
                double tod = hoursAbs % 24.0;
                if (r.WaitTimer <= 0 && (tod >= 22.5 || tod < 5.5))
                {
                    // ночной отбой — до подъёма своей смены
                    r.Phase = ResPhase.Sleep;
                    r.WakeAbs = hoursAbs +
                        PedGraph.HoursUntil(hoursAbs, WakeHourOfDay(r));
                    break;
                }
                if (r.WaitTimer <= 0)
                {
                    // Ф17.15: школьник — будни 07:00–08:30 в школу; вне окна
                    // (после уроков/выходные) сидит дома (v1, поездки — v2)
                    bool schoolRun = r.IsStudent && r.SchoolNode >= 0 &&
                        PedSim.WeekdayFromHours(hoursAbs) < 5 &&
                        tod >= 7.0 && tod < 8.3;
                    if (r.IsStudent && r.SchoolNode >= 0 && !schoolRun)
                    {
                        r.WaitTimer = 0.5;
                    }
                    else if (schoolRun)
                    {
                        r.Route = graph.Route(r.HomeNode, r.SchoolNode);
                        if (r.Route is { Count: >= 2 })
                        {
                            r.Phase = ResPhase.Walk;
                            r.RouteIdx = -1;   // Ф17.35: от двери дома — доводка до узла
                            r.EdgeT = 0f;
                            r.WalkGoal = 3;
                            r.Track += $"school-run@{r.Tod(hoursAbs):F1} ";
                        }
                        else r.WaitTimer = 0.5;
                    }
                    else
                    {
                        r.Route = graph.Route(r.HomeNode,
                            r.WalkGoal == 1 ? r.WorkNode
                                : r.WalkGoal == 2 ? r.HomeNode : r.StopNode);
                        if (r.Route is { Count: >= 2 })
                        {
                            r.Phase = ResPhase.Walk;
                            r.RouteIdx = -1;   // Ф17.35: от двери дома — доводка до узла
                            r.EdgeT = 0f;
                            r.Track += $"out@{r.Tod(hoursAbs):F1} ";
                        }
                        else
                        {
                            r.WaitTimer = 0.5; // дом отрезан от графа: час до повтора
                        }
                    }
                }
                break;

            case ResPhase.Walk:
                StepWalk(dt, dtHours, r, graph, hoursAbs, mustWait);
                break;

            case ResPhase.AtStop:
                r.WaitTimer -= dtHours;
                if (r.WaitTimer <= 0)
                {
                    // v1 (M3 заменит на автобус): «не дождался» — пешком к работе;
                    // Ф17.32: после пересадки стартуем от остановки-соседа
                    int fromNode = r.TransferNode >= 0 ? r.TransferNode
                        : r.StopNode;
                    r.Route = graph.Route(fromNode, r.WorkNode);
                    if (r.Route is { Count: >= 2 })
                    {
                        r.TransferNode = -1;
                        r.Phase = ResPhase.Walk;
                        r.RouteIdx = 0;
                        r.EdgeT = 0f;
                        r.DoorLegTo = r.WorkPos;  // Ф17.35: приход у двери работы
                        r.WalkGoal = 1;
                        r.Track += $"walk2work@{r.Tod(hoursAbs):F1} ";
                    }
                    else r.WaitTimer = 0.5;
                }
                break;

            case ResPhase.Work:
                // обед в столовой (M5 §8.1/8.5): окно 12–14 ч, один раз в день;
                // при редких кадрах окно может проскочить между тиками — ловим
                // пересечение (prevTod < 14 && tod >= 12), как пережидания M2
                double todEco = hoursAbs % 24.0;
                double prevTodEco = (hoursAbs - dtHours) % 24.0;
                int today = (int)(hoursAbs / 24.0);
                if (r.LunchPaid != today && prevTodEco < 14.0 && todEco >= 12.0 &&
                    EconomySim.TryLunch(todEco))
                    r.LunchPaid = today;
                if (hoursAbs >= r.WorkEndAbs)
                {
                    r.Wallet += EconomySim.PayWage(r.Shift); // зарплата смены (M5)
                    r.Route = graph.Route(r.WorkNode, r.HomeNode);
                    if (r.Route is { Count: >= 2 })
                    {
                        r.Phase = ResPhase.Walk;
                        r.RouteIdx = -1;   // Ф17.35: от двери работы (или узла — старт «на работе»)
                        r.EdgeT = 0f;
                        r.DoorLegTo = r.HomePos;  // Ф17.35: приход к двери дома
                        r.WalkGoal = 2;
                        r.Track += $"home-bound@{r.Tod(hoursAbs):F1} ";
                    }
                    else r.WorkEndAbs += 0.5; // нет пути — «переработка»
                }
                break;

            case ResPhase.AtSchool:
                // Ф17.15: уроки до 14:00 → пешком домой (без зарплаты/обеда)
                if (hoursAbs >= r.SchoolEndAbs)
                {
                    r.Route = graph.Route(r.SchoolNode, r.HomeNode);
                    if (r.Route is { Count: >= 2 })
                    {
                        r.Phase = ResPhase.Walk;
                        r.RouteIdx = 0;
                        r.EdgeT = 0f;
                        r.DoorLegTo = r.HomePos;  // Ф17.35: приход к двери дома
                        r.WalkGoal = 2;
                        r.Track += $"home-bound@{r.Tod(hoursAbs):F1} ";
                    }
                    else r.SchoolEndAbs += 0.5;
                }
                break;
        }
    }

    private static double WakeHourOfDay(Resident r) => r.Shift switch
    {
        ResShift.Morning => 6.2,
        ResShift.Day => 7.5,
        _ => 20.4, // ночная смена
    };

    private static void StepWalk(float dt, double dtHours, Resident r,
        PedGraph graph, double hoursAbs, Func<int, bool> mustWait)
    {
        if (r.Route == null)
        {
            Arrive(r, hoursAbs);
            return;
        }
        // Ф17.35: доводка до двери — прямая вне графа после маршрута
        // (короткий перегон ≤ 25 м, ожидания переходов не нужны)
        if (r.RouteIdx + 1 >= r.Route.Count)
        {
            if (r.DoorLegTo.HasValue)
            {
                var door = r.DoorLegTo.Value;
                var to = door - r.Pos;
                if (to.Length() <= MathF.Max(r.Speed * dt, 1e-4f))
                {
                    r.Pos = door;
                    r.DoorLegTo = null;
                    Arrive(r, hoursAbs);
                    return;
                }
                r.Fwd = to.Normalized();
                r.Pos = StepDoorLeg(r.Pos, door, dt, r.Speed);
                return;
            }
            r.Pos = graph.Nodes[r.Route[^1]];
            Arrive(r, hoursAbs);
            return;
        }
        // Ф17.35: выход из подъезда — доводка от двери до первого узла
        // маршрута (RouteIdx = -1 у маршрутов, стартующих из дома/работы)
        if (r.RouteIdx < 0)
        {
            var start = graph.Nodes[r.Route[0]];
            var to = start - r.Pos;
            if (to.Length() <= MathF.Max(r.Speed * dt, 1e-4f))
            {
                r.Pos = start;
                r.RouteIdx = 0;
                r.EdgeT = 0f;
                return;
            }
            r.Fwd = to.Normalized();
            r.Pos = StepDoorLeg(r.Pos, start, dt, r.Speed);
            return;
        }
        // переход закрыт → стоим на узле
        if (r.EdgeT <= 0.01f && mustWait(r.Route[r.RouteIdx]))
            return;

        int a = r.Route[r.RouteIdx];
        int b = r.Route[r.RouteIdx + 1];
        float len = MathF.Max(graph.EdgeLen(a, b), 0.5f);
        // Ф17.31: в панике бежит по маршруту (2.6 м/с против 1.2 м/с шага)
        r.EdgeT += (r.PanicT > 0f ? PanicSpeed : r.Speed) * dt;
        if (r.EdgeT >= len)
        {
            r.RouteIdx++;
            r.EdgeT = 0f;
            if (r.RouteIdx + 1 >= r.Route.Count)
            {
                r.Pos = graph.Nodes[r.Route[^1]];
                if (!r.DoorLegTo.HasValue)    // Ф17.35: есть доводка до двери —
                    Arrive(r, hoursAbs);      // Arrive после неё (следующий кадр)
                return;
            }
            a = r.Route[r.RouteIdx];
            b = r.Route[r.RouteIdx + 1];
        }
        var pa = graph.Nodes[a];
        var pb = graph.Nodes[b];
        var dir = pb - pa;
        dir.Y = 0;
        float t = Math.Clamp(r.EdgeT / MathF.Max(graph.EdgeLen(a, b), 0.5f), 0f, 1f);
        var fwd = dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Forward;
        var right = new Vector3(-fwd.Z, 0f, fwd.X);
        r.Pos = pa.Lerp(pb, t) + right * r.LateralOffset;
        r.Fwd = fwd;
    }

    private static void Arrive(Resident r, double hoursAbs)
    {
        r.Route = null;
        switch (r.WalkGoal)
        {
            case 0: // дошёл до остановки
                r.Phase = ResPhase.AtStop;
                r.Rng = r.Rng * 1664525u + 1013904223u;
                // ожидание автобуса 6–15 игровых минут (окно для посадки M3)
                r.WaitTimer = 0.10 + (r.Rng >> 8 & 63) / 63f * 0.15;
                r.Track += $"stop@{r.Tod(hoursAbs):F1} ";
                ArrivedStops++;
                break;
            case 1: // на работе
                r.Phase = ResPhase.Work;
                r.WorkEndAbs = hoursAbs + ShiftLen;
                r.Track += $"work@{r.Tod(hoursAbs):F1} ";
                ArrivedWork++;
                break;
            case 3: // дошёл до школы (Ф17.15): уроки до 14:00
                r.Phase = ResPhase.AtSchool;
                r.SchoolEndAbs = hoursAbs + PedGraph.HoursUntil(hoursAbs, 14.0);
                r.Track += $"school@{r.Tod(hoursAbs):F1} ";
                ArrivedSchool++;
                break;
            default: // дома
                r.Phase = ResPhase.Home;
                r.WalkGoal = 0;
                r.Rng = r.Rng * 1664525u + 1013904223u;
                r.WaitTimer = r.WaitHours(r.Profile);
                r.Track += $"home@{r.Tod(hoursAbs):F1} ";
                ArrivedHome++;
                break;
        }
    }
}
