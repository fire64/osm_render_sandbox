using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Контур здания для коллизий игрока (Ф17.1 M0 v0.86, GAME_CONCEPT.md §3/§11).
/// Внешнее кольцо в мировых метрах XZ; стены считаются от BaseY до TopY.
/// Собирается в OsmMeshBuilder.BuildBuilding при CollectFootprints=true.
/// </summary>
public sealed class BuildingFootprint
{
    public Vector2[] Points;   // вершины кольца, мировые метры XZ
    public float BaseY;        // низ стен (мировая Y)
    public float TopY;         // верх стен
}

/// <summary>
/// Грид коллизий по контурам зданий (Ф17.1 M0). Пространственный хэш рёбер
/// контуров (ячейка 8 м); разрешение движения — circle-vs-segment pushout
/// со скольжением вдоль стены. Без физдвижка: детерминированно, дёшево на
/// llvmpipe, безопасно в песочнице 4 ГБ. Подземные этажи (layer&lt;0) и
/// структуры ниже ног игрока стен не считают (порог по BaseY/TopY).
/// </summary>
public sealed class CollisionGrid
{
    private const float Cell = 8f;      // размер ячейки, м
    private const float Margin = 2.0f;  // запас ячеек под радиусы (макс. 1.3 м у ТС)

    private readonly struct Seg
    {
        public readonly float Ax, Az, Bx, Bz, BaseY, TopY;
        public Seg(float ax, float az, float bx, float bz, float baseY, float topY)
        { Ax = ax; Az = az; Bx = bx; Bz = bz; BaseY = baseY; TopY = topY; }
    }

    private readonly Dictionary<(int, int), List<Seg>> _cells = new();

    /// <summary>Рёбер в гриде (диагностика/selftest).</summary>
    public int SegCount { get; private set; }
    /// <summary>Контуров добавлено (диагностика/selftest).</summary>
    public int FootprintCount { get; private set; }

    public void AddFootprint(BuildingFootprint fp)
    {
        if (fp?.Points == null || fp.Points.Length < 2) return;
        FootprintCount++;
        var p = fp.Points;
        for (int i = 0; i < p.Length; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Length];
            AddSeg(a.X, a.Y, b.X, b.Y, fp.BaseY, fp.TopY);
        }
    }

    public void AddSeg(float ax, float az, float bx, float bz, float baseY, float topY)
    {
        SegCount++;
        var seg = new Seg(ax, az, bx, bz, baseY, topY);
        int x0 = CellOf(MathF.Min(ax, bx) - Margin);
        int x1 = CellOf(MathF.Max(ax, bx) + Margin);
        int z0 = CellOf(MathF.Min(az, bz) - Margin);
        int z1 = CellOf(MathF.Max(az, bz) + Margin);
        for (int cx = x0; cx <= x1; cx++)
            for (int cz = z0; cz <= z1; cz++)
            {
                if (!_cells.TryGetValue((cx, cz), out var list))
                    _cells[(cx, cz)] = list = new List<Seg>(4);
                list.Add(seg);
            }
    }

    private static int CellOf(float v) => (int)MathF.Floor(v / Cell);

    /// <summary>Стена блокирует на высоте ног: ниже верха и выше основания-подвала.</summary>
    private static bool SegBlocks(Seg s, float feetY) =>
        feetY < s.TopY - 0.25f && feetY > s.BaseY - 1.5f;

    /// <summary>Точка свободна: нет стен в радиусе r (для камеры/выхода из ТС).</summary>
    public bool Free(Vector2 p, float r, float feetY)
    {
        int cx = CellOf(p.X), cz = CellOf(p.Y);
        for (int ix = cx - 1; ix <= cx + 1; ix++)
            for (int iz = cz - 1; iz <= cz + 1; iz++)
            {
                if (!_cells.TryGetValue((ix, iz), out var list)) continue;
                foreach (var s in list)
                {
                    if (!SegBlocks(s, feetY)) continue;
                    if (DistPointSeg(p, s) < r) return false;
                }
            }
        return true;
    }

    /// <summary>
    /// Разрешить движение from→to телу радиуса r на высоте ног feetY:
    /// выталкивание из стен с сохранением касательной составляющей (скольжение).
    /// Длинные перемещения режутся на подшаги ≤ r·0.8 — сквозь стену
    /// не проскочить даже при рывке камеры/ТС (анти-туннель).
    /// </summary>
    public Vector2 Resolve(Vector2 from, Vector2 to, float r, float feetY)
    {
        float len = (to - from).Length();
        int steps = (int)MathF.Ceiling(len / (r * 0.8f));
        if (steps < 1) steps = 1;
        if (steps > 64) steps = 64; // телепорт: ограничиваем стоимость
        var step = steps > 1 ? (to - from) / steps : to - from;
        var pos = from;
        for (int i = 0; i < steps; i++)
        {
            pos = PushOut(pos + step, r, feetY, from);
        }
        return pos;
    }

    /// <summary>Выталкивание точки из стен (до 3 итераций по соседним рёбрам).</summary>
    private Vector2 PushOut(Vector2 pos, float r, float feetY, Vector2 fromDir)
    {
        for (int it = 0; it < 3; it++)
        {
            bool pushed = false;
            int cx = CellOf(pos.X), cz = CellOf(pos.Y);
            for (int ix = cx - 1; ix <= cx + 1; ix++)
                for (int iz = cz - 1; iz <= cz + 1; iz++)
                {
                    if (!_cells.TryGetValue((ix, iz), out var list)) continue;
                    foreach (var s in list)
                    {
                        if (!SegBlocks(s, feetY)) continue;
                        float abx = s.Bx - s.Ax, abz = s.Bz - s.Az;
                        float t = ((pos.X - s.Ax) * abx + (pos.Y - s.Az) * abz)
                                  / (abx * abx + abz * abz);
                        t = Math.Clamp(t, 0f, 1f);
                        float qx = s.Ax + abx * t, qz = s.Az + abz * t;
                        float dx = pos.X - qx, dz = pos.Y - qz;
                        float d2 = dx * dx + dz * dz;
                        if (d2 >= r * r) continue;
                        float d = MathF.Sqrt(d2);
                        if (d < 1e-4f)
                        {
                            // центр на стене — выталкивание по нормали в сторону «откуда шли»
                            float nx = -abz, nz = abx;
                            float len = MathF.Sqrt(nx * nx + nz * nz);
                            nx /= len; nz /= len;
                            if ((fromDir.X - qx) * nx + (fromDir.Y - qz) * nz < 0)
                            { nx = -nx; nz = -nz; }
                            pos = new Vector2(qx + nx * r, qz + nz * r);
                        }
                        else
                            pos = new Vector2(qx + dx / d * r, qz + dz / d * r);
                        pushed = true;
                    }
                }
            if (!pushed) break;
        }
        return pos;
    }

    /// <summary>
    /// Подтягивание камеры 3-го лица: марш от «глаз» к желаемой позиции,
    /// возвращается самая дальняя свободная точка (стены не срезают обзор).
    /// </summary>
    public Vector3 Occlude(Vector3 from, Vector3 to, float r)
    {
        for (int k = 8; k >= 1; k--)
        {
            float t = k / 8f;
            var p = new Vector3(
                Mathf.Lerp(from.X, to.X, t),
                Mathf.Lerp(from.Y, to.Y, t),
                Mathf.Lerp(from.Z, to.Z, t));
            if (Free(new Vector2(p.X, p.Z), r, p.Y - 1.7f)) return p;
        }
        return from;
    }

    private static float DistPointSeg(Vector2 p, Seg s)
    {
        float abx = s.Bx - s.Ax, abz = s.Bz - s.Az;
        float t = ((p.X - s.Ax) * abx + (p.Y - s.Az) * abz) / (abx * abx + abz * abz);
        t = Math.Clamp(t, 0f, 1f);
        float qx = s.Ax + abx * t, qz = s.Az + abz * t;
        float dx = p.X - qx, dz = p.Y - qz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}

/// <summary>
/// ТС игрока — плейсхолдер M0 (Ф17.1, GDD §5.9/§12.4): бокс + колёса,
/// аркадная кинематика (без rigid-body): газ/тормоз/задний ход, поворот
/// по скорости, ручник; столкновение о стену гасит ход. Настоящая модель
/// и физика приходят с ассетами пользователя (контракт GDD §12).
/// </summary>
public sealed class PlayerCar
{
    public Vector2 Pos;      // XZ, мировые метры
    public float Heading;    // рад (yaw Godot; 0 → вперёд на −Z)
    public float Speed;      // м/с, +вперёд / −назад
    public Node3D Root;      // меш-плейсхолдер (создаётся в PlayerAgentNode)

    public const float MaxSpeed = 25f; // 90 км/ч
    public const float MaxRev = 7f;    // 25 км/ч назад
    private const float Accel = 7f;
    private const float Brake = 12f;
    private const float Drag = 2.2f;
    public const float WheelR = 0.33f; // радиус колеса — нужен и меш-плейсхолдеру

    private readonly MeshInstance3D[] _wheels = new MeshInstance3D[4];
    private float _spin;

    public Vector2 ForwardXZ() => new(-MathF.Sin(Heading), -MathF.Cos(Heading));

    /// <summary>Шаг кинематики: руль (a/d), газ/тормоз (w/s), ручник (space).</summary>
    public void Step(float dt, CollisionGrid grid, Func<float, float, float> ground,
        bool w, bool s, bool a, bool d, bool hand)
    {
        // Поворот только на ходу, темп растёт со скоростью; на заднем ходу инверт.
        float steer = (a ? 1f : 0f) - (d ? 1f : 0f);
        float frac = Mathf.Clamp(MathF.Abs(Speed) / 10f, 0f, 1f);
        float turn = (hand ? 2.4f : 1.7f) * (0.35f + 0.65f * frac);
        if (MathF.Abs(Speed) > 0.05f)
            Heading += steer * turn * dt * (Speed < 0f ? -1f : 1f);

        float thr = (w ? 1f : 0f) - (s ? 1f : 0f);
        if (thr > 0)
            Speed = MathF.Min(Speed + Accel * dt * (hand ? 0.35f : 1f), MaxSpeed);
        else if (thr < 0)
        {
            if (Speed > 0.3f) Speed = MathF.Max(Speed - Brake * dt, 0f);
            else Speed = MathF.Max(Speed - Accel * 0.6f * dt, -MaxRev);
        }
        else
        {
            float drop = (hand ? 6f : Drag) * dt;
            Speed = MathF.Abs(Speed) <= drop ? 0f : Speed - MathF.Sign(Speed) * drop;
        }

        Vector2 from = Pos;
        Vector2 next = Pos + ForwardXZ() * (Speed * dt);
        Vector2 resolved = grid != null
            ? grid.Resolve(from, next, 1.3f, ground(Pos.X, Pos.Y))
            : next;
        // застряли в стене на ходу — гасим ход (упрощённая «авария» M0)
        if (resolved.DistanceSquaredTo(next) > 0.0025f && MathF.Abs(Speed) > 1f)
            Speed *= 0.4f;
        Pos = resolved;
        _spin += Speed * dt / WheelR;
        Apply(ground);
    }

    /// <summary>Синхронизация меша с состоянием (позиция/курс/вращение колёс).</summary>
    public void Apply(Func<float, float, float> ground)
    {
        if (Root == null) return;
        Root.Position = new Vector3(Pos.X, ground(Pos.X, Pos.Y), Pos.Y);
        Root.Rotation = new Vector3(0f, Heading, 0f);
        for (int i = 0; i < _wheels.Length; i++)
            if (_wheels[i] != null)
                _wheels[i].Rotation = new Vector3(_spin, 0f, Mathf.Pi / 2f);
    }

    public void BindWheel(int i, MeshInstance3D mi) => _wheels[i] = mi;
}

/// <summary>
/// ТС игрока — автобус (Ф17.17, GDD §8.2/§9.1): аркадная кинематика
/// PlayerCar с габаритами и темпом ОТ (14 м/с ≈ 50 км/ч). Настоящая
/// модель и физика приходят с ассетами пользователя (контракт GDD §12).
/// </summary>
public sealed class PlayerBus
{
    public Vector2 Pos;      // XZ, мировые метры
    public float Heading;    // рад (yaw Godot; 0 → вперёд на −Z)
    public float Speed;      // м/с, +вперёд / −назад
    public Node3D Root;

    public const float MaxSpeed = 14f;  // 50 км/ч
    public const float MaxRev = 3f;
    private const float Accel = 4.5f;
    private const float Brake = 8f;
    private const float Drag = 1.8f;
    public const float WheelR = 0.45f;

    private readonly MeshInstance3D[] _wheels = new MeshInstance3D[4];
    private float _spin;

    public Vector2 ForwardXZ() => new(-MathF.Sin(Heading), -MathF.Cos(Heading));

    /// <summary>Шаг кинематики: руль (a/d), газ/тормоз (w/s) — без ручника.</summary>
    public void Step(float dt, CollisionGrid grid, Func<float, float, float> ground,
        bool w, bool s, bool a, bool d)
    {
        float steer = (a ? 1f : 0f) - (d ? 1f : 0f);
        float frac = Mathf.Clamp(MathF.Abs(Speed) / 10f, 0f, 1f);
        float turn = 1.1f * (0.4f + 0.6f * frac);
        if (MathF.Abs(Speed) > 0.05f)
            Heading += steer * turn * dt * (Speed < 0f ? -1f : 1f);

        float thr = (w ? 1f : 0f) - (s ? 1f : 0f);
        if (thr > 0)
            Speed = MathF.Min(Speed + Accel * dt, MaxSpeed);
        else if (thr < 0)
        {
            if (Speed > 0.3f) Speed = MathF.Max(Speed - Brake * dt, 0f);
            else Speed = MathF.Max(Speed - Accel * 0.6f * dt, -MaxRev);
        }
        else
        {
            float drop = Drag * dt;
            Speed = MathF.Abs(Speed) <= drop ? 0f : Speed - MathF.Sign(Speed) * drop;
        }

        Vector2 from = Pos;
        Vector2 next = Pos + ForwardXZ() * (Speed * dt);
        Vector2 resolved = grid != null
            ? grid.Resolve(from, next, 1.75f, ground(Pos.X, Pos.Y))
            : next;
        // «Клин»: Resolve вернул исходную точку при ненулевом шаге —
        // габарит зажат контуром. После 1 с упора — аркадный «переезд» M0.
        float want = MathF.Abs(Speed) * dt;
        if (want > 1e-6f && resolved.DistanceSquaredTo(from) < 1e-6f)
        {
            _stuck += dt;
            if (_stuck > 1.0f)
            {
                resolved = from + ForwardXZ() * 2f;
                _stuck = 0f;
                Speed *= 0.5f;
            }
            else Speed *= 0.9f;
        }
        else if (want > 1e-6f) _stuck = 0f;
        Pos = resolved;
        _spin += Speed * dt / WheelR;
        Apply(ground);
    }

    private float _stuck;

    /// <summary>Синхронизация меша с состоянием.</summary>
    public void Apply(Func<float, float, float> ground)
    {
        if (Root == null) return;
        Root.Position = new Vector3(Pos.X, ground(Pos.X, Pos.Y), Pos.Y);
        Root.Rotation = new Vector3(0f, Heading, 0f);
        for (int i = 0; i < _wheels.Length; i++)
            if (_wheels[i] != null)
                _wheels[i].Rotation = new Vector3(_spin, 0f, Mathf.Pi / 2f);
    }

    public void BindWheel(int i, MeshInstance3D mi) => _wheels[i] = mi;
}

/// <summary>
/// Игрок-житель (Ф17.1 M0 v0.86, GDD §3): пешеход с коллизиями по контурам
/// зданий, камера 1/3-го лица (V) и вход в ТС-плейсхолдер (F). Тело —
/// честный плейсхолдер-капсула до прихода скелетных моделей (GDD §12.4).
/// Включается GOR_PLAYER=1 — автопрогоны ведут себя как раньше.
/// Параметры: GOR_PLAYER_SPAWN=x,z (спавн, мир/м), GOR_PLAYER_CAR_AT=x,z[,yaw°],
/// GOR_PLAYER_VIEW=1st|3rd (начальный вид).
/// </summary>
public partial class PlayerAgentNode : Node3D
{
    /// <summary>Игрок включён? (GOR_PLAYER=1; по умолчанию выключен.)</summary>
    public static bool Enabled
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_PLAYER");
            return v == "1" || (v != null &&
                v.Equals("true", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string EnvStr(string name, string def)
    {
        string v = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(v) ? def : v;
    }

    public CollisionGrid Grid;
    public Func<float, float, float> GroundAt;   // рельеф: Main.SampleWorldGround
    public Func<bool> InputBlocked;              // оверлеи/поиск — ввод приостановлен
    public FreeFlyCamera Cam;

    /// <summary>Игрок внутри ТС-плейсхолдера.</summary>
    public bool InCar { get; private set; }
    public PlayerCar Car;

    /// <summary>Ф17.17: автобус смены (спавнит LivingCity у терминала линии)
    /// и автопилот демо-прогона (рулит по пути линии, GOR_BUS_DEMO=1).</summary>
    public PlayerBus Bus;
    public bool InBus { get; private set; }
    public Func<PlayerBus, (bool W, bool S, bool A, bool D)> BusAutoInput;

    /// <summary>Ф17.17: демо-автопилот едет по осевой без коллизий — как
    /// сим-автобусы (M0 аркада; у игрока в смене коллизии остаются).</summary>
    public bool BusNoCollide;

    // Ф17.23: демо-смена пожарного — «газ»/«тормоз» и выход ведёт
    // LivingCity.StepFireJob (газ — к пожару, тормоз — у точки струи)
    public bool FireDemoDrive;
    public bool FireDemoBrake;
    public bool FireDemoQuit;

    // Ф17.24: демо-смена медика — «газ»/«тормоз» и выход ведёт
    // LivingCity.StepMedJob (газ — к пациенту, тормоз — у точки помощи)
    public bool MedDemoDrive;
    public bool MedDemoBrake;
    public bool MedDemoQuit;

    // Ф17.25: демо-смена полицейского — «газ»/«тормоз» и выход ведёт
    // LivingCity.StepPoliceJob (газ — к драке, тормоз — у точки задержания)
    public bool PolDemoDrive;
    public bool PolDemoBrake;
    public bool PolDemoQuit;

    // Ф17.26: демо-смена продавца — игрок пешком у кассы, ведёт
    // LivingCity.StepShopJob (спавн/обслуживание/закрытие); выход по флагу
    public bool ShopDemoQuit;

    // Ф17.27: розыск-демо — игрок пешком, сценарий ведёт
    // LivingCity.StepWanted (нарушения/окрик/задержание); выход по флагу
    public bool WantedDemoQuit;

    /// <summary>Скорость для HUD: км/ч (в ТС — машины, пешком — своя камера).</summary>
    public float SpeedKmh =>
        InCar ? MathF.Abs(Car?.Speed ?? 0f) * 3.6f : (Cam?.Speed ?? 0f) * 3.6f;

    private Vector3 _playerPos;   // якорь «глаз» (синхронизирован с камерой)
    private MeshInstance3D _body;

    /// <summary>Собрать игрока после билда города (Main, рядом с LivingCity.Mount).</summary>
    public static PlayerAgentNode Mount(OsmMeshBuilder.Result res, Node parent,
        FreeFlyCamera cam, Func<float, float, float> ground, Func<bool> blocked)
    {
        var grid = new CollisionGrid();
        if (res.Footprints != null)
            foreach (var fp in res.Footprints)
                grid.AddFootprint(fp);

        var node = new PlayerAgentNode
        {
            Grid = grid,
            Cam = cam,
            GroundAt = ground,
            InputBlocked = blocked,
        };
        parent.AddChild(node);
        node.Setup();

        var carAt = node.Car != null
            ? $"машина ({node.Car.Pos.X:F0},{node.Car.Pos.Y:F0})"
            : "машина: GOR_CAR=0";
        GD.Print($"[player] житель включён: контуров {grid.FootprintCount}, " +
                 $"рёбер {grid.SegCount}; {carAt}");
        return node;
    }

    private void Setup()
    {
        // Спавн: GOR_PLAYER_SPAWN=x,z (мир, м) — по умолчанию район эталонной позы.
        var sp = EnvStr("GOR_PLAYER_SPAWN", "912,368").Split(',');
        float sx = float.Parse(sp[0], System.Globalization.CultureInfo.InvariantCulture);
        float sz = sp.Length > 1
            ? float.Parse(sp[1], System.Globalization.CultureInfo.InvariantCulture) : 0f;

        // Камера: сразу в пешехода на уровне глаз 1.7 м (v0.37), фильтр коллизий.
        _playerPos = new Vector3(sx, GroundAt(sx, sz) + 1.7f, sz);
        Cam.GlobalPosition = _playerPos;
        Cam.SetPedestrian(true);
        Cam.PedFilter = FilterMove;
        Cam.Occlude = (a, b) => Grid.Occlude(a, b, 0.35f);
        Cam.ThirdPerson = EnvStr("GOR_PLAYER_VIEW", "1st")
            .Equals("3rd", StringComparison.OrdinalIgnoreCase);

        // Тело-плейсхолдер: капсула «оранжевый житель» (видна только в 3-м лице).
        _body = new MeshInstance3D
        {
            Mesh = new CapsuleMesh { Radius = 0.32f, Height = 1.75f },
            Position = new Vector3(sx, GroundAt(sx, sz), sz),
        };
        _body.MaterialOverride = MakeMat(new Color(0.95f, 0.55f, 0.15f),
            new Color(0.18f, 0.09f, 0.02f));
        AddChild(_body);
        _body.Visible = false;

        // ТС-плейсхолдер: GOR_PLAYER_CAR_AT=x,z[,yaw°], по умолчанию рядом со спавном.
        if (EnvStr("GOR_CAR", "1") != "0")
        {
            var ca = EnvStr("GOR_PLAYER_CAR_AT",
                $"{sx + 4.5f:0}, {sz:0}, 270").Replace(" ", "").Split(',');
            float cx = float.Parse(ca[0], System.Globalization.CultureInfo.InvariantCulture);
            float cz = ca.Length > 1
                ? float.Parse(ca[1], System.Globalization.CultureInfo.InvariantCulture) : sz;
            float cy = ca.Length > 2
                ? float.Parse(ca[2], System.Globalization.CultureInfo.InvariantCulture)
                  * Mathf.Pi / 180f : 0f;
            Car = new PlayerCar { Pos = new Vector2(cx, cz), Heading = cy, Speed = 0f };
            BuildCarMesh();
            Car.Apply(GroundAt);
        }
    }

    private MeshInstance3D _carBody;   // Ф17.16: перекраска в таксистский жёлтый

    /// <summary>Ф17.17: автобус смены — спавн у терминала линии (LivingCity).</summary>
    public void SpawnBus(Vector2 pos, float yawDeg)
    {
        Bus = new PlayerBus
        { Pos = pos, Heading = yawDeg * Mathf.Pi / 180f, Speed = 0f };
        BuildBusMesh();
        Bus.Apply(GroundAt);
        GD.Print($"[bus] автобус смены на стоянке ({pos.X:F0},{pos.Y:F0}), " +
                 $"курс {yawDeg:F0}° — [F] сесть");
    }

    private void BuildBusMesh()
    {
        Bus.Root = new Node3D();
        AddChild(Bus.Root);
        var body = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(2.5f, 2.4f, 9.5f) },
            Position = new Vector3(0f, 1.45f, 0f),
        };
        body.MaterialOverride = MakeMat(new Color(0.14f, 0.44f, 0.78f)); // палитра ОТ
        Bus.Root.AddChild(body);
        var win = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(2.34f, 0.75f, 8.9f) },
            Position = new Vector3(0f, 2.15f, 0.1f),
        };
        // Ф17.19: окна полупрозрачны — вошедшие пассажиры (§4.5) видны
        win.MaterialOverride = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.10f, 0.14f, 0.18f, 0.55f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.25f,
            Metallic = 0.1f,
        };
        Bus.Root.AddChild(win);
        var lights = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.9f, 0.14f, 0.06f) },
            Position = new Vector3(0f, 1.1f, -4.76f),
        };
        lights.MaterialOverride = MakeMat(new Color(1f, 0.95f, 0.8f),
            new Color(0.9f, 0.85f, 0.6f));
        Bus.Root.AddChild(lights);
        var tails = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.9f, 0.12f, 0.06f) },
            Position = new Vector3(0f, 1.1f, 4.76f),
        };
        tails.MaterialOverride = MakeMat(new Color(0.6f, 0.05f, 0.04f),
            new Color(0.55f, 0.03f, 0.02f));
        Bus.Root.AddChild(tails);
        var wpos = new[]
        {
            new Vector3(-1.05f, 0.45f, -3.2f), new Vector3(1.05f, 0.45f, -3.2f),
            new Vector3(-1.05f, 0.45f, 3.2f),  new Vector3(1.05f, 0.45f, 3.2f),
        };
        for (int i = 0; i < 4; i++)
        {
            var w = new MeshInstance3D
            {
                Mesh = new CylinderMesh
                { TopRadius = PlayerBus.WheelR, BottomRadius = PlayerBus.WheelR, Height = 0.3f },
                Position = wpos[i],
            };
            w.MaterialOverride = MakeMat(new Color(0.08f, 0.08f, 0.09f));
            var hub = new MeshInstance3D
            { Mesh = new BoxMesh { Size = new Vector3(0.3f, 0.12f, 0.12f) } };
            hub.MaterialOverride = MakeMat(new Color(0.55f, 0.55f, 0.58f));
            w.AddChild(hub);
            Bus.Root.AddChild(w);
            Bus.BindWheel(i, w);
        }
    }

    /// <summary>F: сесть/выйти из автобуса смены (у двери, дистанция 6.5 м).</summary>
    public void ToggleBus()
    {
        if (Cam == null || Bus == null) return;
        if (InBus)
        {
            var f = Bus.ForwardXZ();
            var side = new Vector2(-f.Y, f.X);
            float gy = GroundAt(Bus.Pos.X, Bus.Pos.Y);
            Vector2 p = Bus.Pos + side * 3.2f;
            if (!Grid.Free(p, 0.42f, gy)) p = Bus.Pos - side * 3.2f;
            if (!Grid.Free(p, 0.42f, gy)) p = Bus.Pos;
            InBus = false;
            Cam.StopMotion();
            Cam.SetPedestrianAt(new Vector3(p.X, gy + 1.7f, p.Y));
            GD.Print("[bus] вышли из автобуса (F — сесть снова)");
            return;
        }
        var pp = Cam.PedPos;
        float dist = new Vector2(pp.X, pp.Z).DistanceTo(Bus.Pos);
        if (dist > 6.5f)
        {
            GD.Print($"[bus] до автобуса {dist:F0} м — подойдите ближе (F)");
            return;
        }
        InBus = true;
        Cam.StopMotion();
        Cam.ThirdPerson = true;
        GD.Print("[bus] сели в автобус: WASD — руль/газ, E — двери, F — выйти");
    }

    private void BuildCarMesh()
    {
        Car.Root = new Node3D();
        AddChild(Car.Root);

        var body = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.85f, 0.6f, 4.1f) },
            Position = new Vector3(0f, 0.62f, 0f),
        };
        body.MaterialOverride = MakeMat(new Color(0.78f, 0.16f, 0.12f));
        _carBody = body;
        Car.Root.AddChild(body);

        var cabin = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.6f, 0.5f, 1.9f) },
            Position = new Vector3(0f, 1.12f, 0.25f),
        };
        // Ф17.19: кабина полупрозрачна — пассажир на сиденье виден (§4.5)
        cabin.MaterialOverride = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.12f, 0.14f, 0.16f, 0.55f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.25f,
            Metallic = 0.1f,
        };
        Car.Root.AddChild(cabin);

        // Фары/стопы — эмиссия (как фонари v0.53): видно ночью без света.
        var lights = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.5f, 0.14f, 0.06f) },
            Position = new Vector3(0f, 0.62f, -2.06f),
        };
        lights.MaterialOverride = MakeMat(new Color(1f, 0.95f, 0.8f),
            new Color(0.9f, 0.85f, 0.6f));
        Car.Root.AddChild(lights);

        var tails = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.5f, 0.12f, 0.06f) },
            Position = new Vector3(0f, 0.62f, 2.06f),
        };
        tails.MaterialOverride = MakeMat(new Color(0.6f, 0.05f, 0.04f),
            new Color(0.55f, 0.03f, 0.02f));
        Car.Root.AddChild(tails);

        // Колёса: цилиндр (ось Y) повёрнут ребром (ось X) + ступица для видимости вращения.
        var wpos = new[]
        {
            new Vector3(-0.85f, 0.33f, -1.35f), new Vector3(0.85f, 0.33f, -1.35f),
            new Vector3(-0.85f, 0.33f, 1.35f),  new Vector3(0.85f, 0.33f, 1.35f),
        };
        for (int i = 0; i < 4; i++)
        {
            var w = new MeshInstance3D
            {
                Mesh = new CylinderMesh { TopRadius = PlayerCar.WheelR, BottomRadius = PlayerCar.WheelR, Height = 0.24f },
                Position = wpos[i],
            };
            w.MaterialOverride = MakeMat(new Color(0.08f, 0.08f, 0.09f));
            var hub = new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(0.26f, 0.1f, 0.1f) },
            };
            hub.MaterialOverride = MakeMat(new Color(0.55f, 0.55f, 0.58f));
            w.AddChild(hub);
            Car.Root.AddChild(w);
            Car.BindWheel(i, w);
        }
    }

    /// <summary>Ф17.16 (§5.7): таксистская перекраска ТС игрока — жёлтый
    /// кузов + светящийся знак «TAXI» на крыше.</summary>
    public void PaintTaxi()
    {
        if (_carBody == null) return;
        _carBody.MaterialOverride = MakeMat(new Color(0.92f, 0.75f, 0.1f));
        var sign = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.62f, 0.16f, 0.22f) },
            Position = new Vector3(0f, 1.45f, -0.1f),
        };
        sign.MaterialOverride = MakeMat(new Color(1f, 0.92f, 0.3f),
            new Color(1f, 0.85f, 0.15f));
        Car.Root?.AddChild(sign);
    }

    /// <summary>Ф17.23 (§5.8): перекраска ТС игрока в пожарную — красный
    /// кузов + светящаяся мигалка на крыше (мигает в LivingCity, как
    /// маячки EMS-юнитов).</summary>
    public void PaintFire()
    {
        if (_carBody == null) return;
        _carBody.MaterialOverride = MakeMat(new Color(0.82f, 0.10f, 0.08f));
        var beacon = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.34f, 0.14f, 0.20f) },
            Position = new Vector3(0f, 1.45f, -0.1f),
        };
        beacon.MaterialOverride = MakeMat(new Color(1f, 0.25f, 0.2f),
            new Color(1f, 0.15f, 0.12f));
        Car.Root?.AddChild(beacon);
    }

    /// <summary>Ф17.24 (§5.8): белый кузов скорой + синяя мигалка.</summary>
    public void PaintMed()
    {
        if (_carBody == null) return;
        _carBody.MaterialOverride = MakeMat(new Color(0.93f, 0.94f, 0.96f));
        var beacon = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.34f, 0.14f, 0.20f) },
            Position = new Vector3(0f, 1.45f, -0.1f),
        };
        beacon.MaterialOverride = MakeMat(new Color(0.3f, 0.5f, 1f),
            new Color(0.25f, 0.45f, 1f));
        Car.Root?.AddChild(beacon);
    }

    /// <summary>Ф17.25 (§5.8): тёмно-синий кузов + красно-синие маяки.</summary>
    public void PaintPolice()
    {
        if (_carBody == null) return;
        _carBody.MaterialOverride = MakeMat(new Color(0.10f, 0.15f, 0.35f));
        var red = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.34f, 0.14f, 0.20f) },
            Position = new Vector3(0.25f, 1.45f, -0.1f),
        };
        red.MaterialOverride = MakeMat(new Color(1f, 0.25f, 0.2f),
            new Color(1f, 0.15f, 0.12f));
        Car.Root?.AddChild(red);
        var blue = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.34f, 0.14f, 0.20f) },
            Position = new Vector3(-0.25f, 1.45f, -0.1f),
        };
        blue.MaterialOverride = MakeMat(new Color(0.3f, 0.5f, 1f),
            new Color(0.25f, 0.45f, 1f));
        Car.Root?.AddChild(blue);
    }

    private static StandardMaterial3D MakeMat(Color albedo, Color? emission = null)
    {
        var m = new StandardMaterial3D { AlbedoColor = albedo };
        if (emission.HasValue)
        {
            m.EmissionEnabled = true;
            m.Emission = emission.Value;
            m.EmissionEnergyMultiplier = 1.6f;
        }
        m.Roughness = 0.7f;
        return m;
    }

    /// <summary>Фильтр движения пешехода: скольжение вдоль стен (радиус 0.42 м).</summary>
    private Vector3 FilterMove(Vector3 from, Vector3 to)
    {
        var r = Grid.Resolve(new Vector2(from.X, from.Z), new Vector2(to.X, to.Z),
            0.42f, to.Y - 1.7f);
        return new Vector3(r.X, to.Y, r.Y);
    }

    public override void _Process(double delta)
    {
        if (Cam == null || _body == null) return;
        float dt = (float)delta;
        bool blocked = InputBlocked?.Invoke() ?? true;

        if (DemoOn) DemoStep(delta);

        if (InCar)
        {
            Cam.DriveMode = true;
            bool w = Input.IsKeyPressed(Key.W), s = Input.IsKeyPressed(Key.S),
                 a = Input.IsKeyPressed(Key.A), d = Input.IsKeyPressed(Key.D),
                 hand = Input.IsKeyPressed(Key.Space);
            if (_demoDriveW) { w = true; s = a = d = hand = false; }
            if (FireDemoBrake) { w = false; s = true; a = d = hand = false; }
            if (MedDemoBrake) { w = false; s = true; a = d = hand = false; }
            if (PolDemoBrake) { w = false; s = true; a = d = hand = false; }
            if (!blocked)
                Car.Step(dt, Grid, GroundAt, w, s, a, d, hand);
            else
                Car.Apply(GroundAt);

            // Камера: за машиной, чуть выше; взгляд — по ходу движения.
            var f = Car.ForwardXZ();
            var fwd3 = new Vector3(f.X, 0f, f.Y);
            var eye = new Vector3(Car.Pos.X, GroundAt(Car.Pos.X, Car.Pos.Y), Car.Pos.Y);
            Cam.GlobalPosition = eye - fwd3 * 7.5f + Vector3.Up * 3.1f;
            Cam.LookAt(eye + fwd3 * 6f + Vector3.Up * 1.4f, Vector3.Up);
            Cam.SyncAngles();
            _body.Visible = false;
            return;
        }

        if (InBus)
        {
            Cam.DriveMode = true;
            bool w = Input.IsKeyPressed(Key.W), s = Input.IsKeyPressed(Key.S),
                 a = Input.IsKeyPressed(Key.A), d = Input.IsKeyPressed(Key.D);
            if (BusAutoInput != null)
            {
                var inp = BusAutoInput(Bus);
                w = inp.W; s = inp.S; a = inp.A; d = inp.D;
            }
            if (!blocked)
                Bus.Step(dt, BusNoCollide ? null : Grid, GroundAt,
                    w, s, a, d);
            else
                Bus.Apply(GroundAt);

            var bf = Bus.ForwardXZ();
            var bfwd3 = new Vector3(bf.X, 0f, bf.Y);
            var beye = new Vector3(Bus.Pos.X, GroundAt(Bus.Pos.X, Bus.Pos.Y), Bus.Pos.Y);
            Cam.GlobalPosition = beye - bfwd3 * 13.5f + Vector3.Up * 5f;
            Cam.LookAt(beye + bfwd3 * 10f + Vector3.Up * 2.5f, Vector3.Up);
            Cam.SyncAngles();
            _body.Visible = false;
            return;
        }

        Cam.DriveMode = false;
        // Ф17.4 (v0.89): пассажир автобуса — камера в кресле, тело скрыто
        if (InBusRide)
        {
            Cam.GlobalPosition = BusRidePos;
            Cam.SyncAngles();
            _body.Visible = false;
            return;
        }
        // Тело следует за якорем «глаз» камеры; виден только в 3-м лице.
        var pp = Cam.PedPos;
        _body.Position = new Vector3(pp.X, pp.Y - 1.7f, pp.Z);
        _body.Rotation = new Vector3(0f, Cam.BodyYaw, 0f);
        _body.Visible = Cam.ThirdPerson;
    }

    /// <summary>Ф17.4 (v0.89): игрок едет пассажиром (позиция задаёт LivingCity).</summary>
    public bool InBusRide { get; private set; }
    public Vector3 BusRidePos { get; set; }

    /// <summary>Сесть пассажиром в автобус (кресло у окна).</summary>
    public void StartBusRide(Vector3 seatPos)
    {
        InBusRide = true;
        BusRidePos = seatPos;
    }

    /// <summary>Выйти из автобуса на платформу остановки.</summary>
    public void EndBusRide(Vector3 exitPos)
    {
        InBusRide = false;
        if (Cam != null) Cam.GlobalPosition = exitPos;
    }

    /// <summary>F: сесть/выйти из ТС-плейсхолдера.</summary>
    public void ToggleCar()
    {
        if (Cam == null || Car == null) return;

        if (InCar)
        {
            // Выход влево от машины; занято — вправо; занято — у самой двери.
            var f = Car.ForwardXZ();
            var side = new Vector2(-f.Y, f.X);
            float gy = GroundAt(Car.Pos.X, Car.Pos.Y);
            Vector2 p = Car.Pos + side * -2.2f;
            if (!Grid.Free(p, 0.42f, gy))
                p = Car.Pos + side * 2.2f;
            if (!Grid.Free(p, 0.42f, gy))
                p = Car.Pos;
            InCar = false;
            Cam.StopMotion();
            Cam.SetPedestrianAt(new Vector3(p.X, gy + 1.7f, p.Y));
            GD.Print("[player] вышли из ТС (F — сесть снова)");
            return;
        }

        var pp = Cam.PedPos;
        float d = new Vector2(pp.X, pp.Z).DistanceTo(Car.Pos);
        if (d > 4.5f)
        {
            GD.Print($"[player] до машины {d:F0} м — подойдите ближе (F)");
            return;
        }
        InCar = true;
        CarEnterCount++;   // Ф17.27: угон — LivingCity.StepWanted разыгрывает сигнализацию
        Cam.StopMotion();
        Cam.ThirdPerson = true; // из машины всегда 3-е лицо
        GD.Print("[player] сели в ТС: WASD — руль/газ, Space — ручник, F — выйти");
    }

    /// <summary>Сколько раз игрок садился в ТС (Ф17.27: триггер угона).</summary>
    public int CarEnterCount { get; private set; }

    /// <summary>Строка режима для HUD-статуса.</summary>
    public string StatusTag() =>
        InBus ? $"автобус {SpeedKmh:F0} км/ч · "
        : InCar ? $"авто {SpeedKmh:F0} км/ч · " : "пешком · ";

    // --- Ф17.1: детерминированная демо-сцена приёмки (GOR_PLAYER_DEMO=1) --
    // Таймлайн (реальные секунды): кадр 1-го лица → 3-е лицо → кадр → у машины →
    // в ТС → поездка (W) → кадры → выход → кадр → Quit. Без ручного ввода.

    private static bool DemoOn =>
        System.Environment.GetEnvironmentVariable("GOR_PLAYER_DEMO") == "1";

    private double _demoT = -1;
    private bool _demoDriveW;
    private double _fireQuitT = -1;   // Ф17.23: момент закрытия смены пожарного
    private double _medQuitT = -1;   // Ф17.24: момент закрытия смены медика
    private double _polQuitT = -1;   // Ф17.25: момент закрытия смены полицейского
    private double _shopQuitT = -1;   // Ф17.26: момент закрытия смены продавца
    private double _wanQuitT = -1;   // Ф17.27: момент завершения розыск-демо
    private readonly HashSet<string> _demoDone = new();

    private void DemoStep(double delta)
    {
        if (_demoT < 0)
            GD.Print("[player] DEMO: старт последовательности приёмки");
        _demoT += delta;
        double t = _demoT;
        var cam = (FreeFlyCamera)Cam;

        void Once(string key, double at, Action act)
        {
            if (t >= at && _demoDone.Add(key)) act();
        }

        // Ф17.17: демо-смена автобусника — к автобусу и внутрь; дальше
        // рулит автопилот LivingCity (по пути линии), выход — GOR_QUIT_AFTER
        if (System.Environment.GetEnvironmentVariable("GOR_BUS_DEMO") == "1")
        {
            Once("nearbus", 2.5, () =>
            {
                if (Bus == null) return;
                var f = Bus.ForwardXZ();
                var side = new Vector2(-f.Y, f.X);
                Cam.SetPedestrianAt(new Vector3(
                    Bus.Pos.X + side.X * 3.2f,
                    GroundAt(Bus.Pos.X, Bus.Pos.Y) + 1.7f,
                    Bus.Pos.Y + side.Y * 3.2f));
            });
            Once("busenter", 3.0, () => ToggleBus());
            return;
        }

        Once("shot1", 0.6, () =>
        {
            GD.Print("[player] DEMO: кадр 1-е лицо");
            cam.RequestScreenshot();
        });
        Once("third", 1.0, () => Cam.ThirdPerson = true);
        Once("shot2", 2.0, () =>
        {
            GD.Print("[player] DEMO: кадр 3-е лицо");
            cam.RequestScreenshot();
        });
        Once("nearcar", 2.5, () =>
        {
            // к двери машины (симуляция шагов — WASD/selftest, тут только кадр)
            var p = Car.Pos - Car.ForwardXZ() * 2.6f;
            Cam.SetPedestrianAt(new Vector3(p.X, GroundAt(p.X, p.Y) + 1.7f, p.Y));
        });
        Once("enter", 3.0, () => ToggleCar());
        if (InCar && t >= 3.2) _demoDriveW = true;
        Once("shot3", 5.0, () =>
        {
            GD.Print("[player] DEMO: кадр в движении");
            cam.RequestScreenshot();
        });
        // Ф17.16: таксист-демо (GOR_TAXI_DEMO=1) — длинная поездка W,
        // живой цикл смены (заказ → посадка → высадка) в автопрогоне
        if (System.Environment.GetEnvironmentVariable("GOR_TAXI_DEMO") == "1")
        {
            if (InCar && t >= 3.2) _demoDriveW = true;
            Once("taxistop", 38.0, () => _demoDriveW = false);
            Once("taxiexit", 38.5, () => ToggleCar());
            if (t >= 39.0)
            {
                GD.Print("[player] DEMO: таксист-смена готова, выход");
                GetTree().Quit();
            }
            return;
        }
        // Ф17.18: курьер-демо (GOR_COURIER_DEMO=1) — поездка W, живой цикл
        // смены курьера (забор → доставка ×3), автозакрытие смены в LivingCity
        if (System.Environment.GetEnvironmentVariable("GOR_COURIER_DEMO") == "1")
        {
            if (InCar && t >= 3.2) _demoDriveW = true;
            Once("courierstop", 32.0, () => _demoDriveW = false);
            Once("courierexit", 32.5, () => ToggleCar());
            if (t >= 33.0)
            {
                GD.Print("[player] DEMO: курьер-смена готова, выход");
                GetTree().Quit();
            }
            return;
        }
        // Ф17.23: пожарный-демо (GOR_FIRE_DEMO=1) — газ/тормоз ведёт
        // LivingCity (FireDemoDrive — к пожару, FireDemoBrake — у точки
        // струи); закрытие смены и выход из ТС — тоже LivingCity
        if (System.Environment.GetEnvironmentVariable("GOR_FIRE_DEMO") == "1")
        {
            _demoDriveW = InCar && FireDemoDrive;
            if (FireDemoQuit)
            {
                if (_fireQuitT < 0) _fireQuitT = t;
                if (t >= _fireQuitT + 1.5)
                {
                    GD.Print("[player] DEMO: смена пожарного закрыта, выход");
                    GetTree().Quit();
                }
            }
            return;
        }
        // Ф17.24: медик-демо (GOR_MED_DEMO=1) — газ/тормоз ведёт
        // LivingCity (MedDemoDrive — к пациенту, MedDemoBrake — у точки
        // помощи); закрытие смены и выход из ТС — тоже LivingCity
        if (System.Environment.GetEnvironmentVariable("GOR_MED_DEMO") == "1")
        {
            _demoDriveW = InCar && MedDemoDrive;
            if (MedDemoQuit)
            {
                if (_medQuitT < 0) _medQuitT = t;
                if (t >= _medQuitT + 1.5)
                {
                    GD.Print("[player] DEMO: смена медика закрыта, выход");
                    GetTree().Quit();
                }
            }
            return;
        }
        // Ф17.25: полицейский-демо (GOR_POLICE_DEMO=1) — газ/тормоз ведёт
        // LivingCity (PolDemoDrive — к драке, PolDemoBrake — у точки
        // задержания); закрытие смены и выход из ТС — тоже LivingCity
        if (System.Environment.GetEnvironmentVariable("GOR_POLICE_DEMO") == "1")
        {
            _demoDriveW = InCar && PolDemoDrive;
            if (PolDemoQuit)
            {
                if (_polQuitT < 0) _polQuitT = t;
                if (t >= _polQuitT + 1.5)
                {
                    GD.Print("[player] DEMO: смена полицейского закрыта, выход");
                    GetTree().Quit();
                }
            }
            return;
        }
        // Ф17.26: продавец-демо (GOR_SHOP_DEMO=1) — игрок пешком у кассы,
        // спавн/обслуживание/закрытие ведёт LivingCity.StepShopJob
        if (System.Environment.GetEnvironmentVariable("GOR_SHOP_DEMO") == "1")
        {
            if (ShopDemoQuit)
            {
                if (_shopQuitT < 0) _shopQuitT = t;
                if (t >= _shopQuitT + 1.5)
                {
                    GD.Print("[player] DEMO: смена продавца закрыта, выход");
                    GetTree().Quit();
                }
            }
            return;
        }
        // Ф17.27: розыск-демо (GOR_WANTED_DEMO=1) — игрок пешком, сценарий
        // нарушений/окрика/задержания ведёт LivingCity.StepWanted
        if (System.Environment.GetEnvironmentVariable("GOR_WANTED_DEMO") == "1")
        {
            if (WantedDemoQuit)
            {
                if (_wanQuitT < 0) _wanQuitT = t;
                if (t >= _wanQuitT + 1.5)
                {
                    GD.Print("[player] DEMO: розыск-сценарий завершён, выход");
                    GetTree().Quit();
                }
            }
            return;
        }
        Once("stop", 5.8, () => _demoDriveW = false);
        Once("exit", 6.2, () => ToggleCar());
        Once("shot4", 7.0, () =>
        {
            GD.Print("[player] DEMO: кадр после выхода");
            cam.RequestScreenshot();
        });
        if (t >= 7.6)
        {
            GD.Print("[player] DEMO: готово, выход");
            GetTree().Quit();
        }
    }
}
