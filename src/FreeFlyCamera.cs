using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Свободная камера (режим GOR_FLY=1, включён по умолчанию):
///   ЛКМ    — захват мыши: обзор взглядом,
///   WASD   — полёт вперёд/назад/влево/вправо относительно взгляда,
///   Space/C— вверх/вниз (мировая ось, без крена),
///   Shift  — ускорение ×4, колесо мыши — базовая скорость,
///   P      — сохранить скриншот, Esc — отпустить мышь,
///   Esc ещё раз — выход.
/// Режим пешехода (v0.37, переключение клавишей N или GOR_PED=1):
///   камера всегда на уровне глаз 1.7 м над рельефом, WASD — ходьба
///   5 км/ч, Shift — бег 12 км/ч, Space/C/колесо не действуют.
/// При FlyEnabled=false (автоматические прогоны GOR_FLY=0) узел ведёт себя
/// как обычная Camera3D: полёт не перехватывается, но пешеходная посадка
/// на рельеф сохраняется (GOR_PED=1 + GOR_POSE — кадр с уровня глаз).
/// </summary>
public partial class FreeFlyCamera : Camera3D
{
    /// <summary>Включить управление полётом (ставится до AddChild).</summary>
    public bool FlyEnabled;

    /// <summary>Запрос на скриншот — обрабатывает Main (нужен доступ к shotDir).</summary>
    public event Action ScreenshotRequested;

    /// <summary>Внешний запрос кадра (демо-сцена игрока Ф17.1): P вне класса недоступно.</summary>
    public void RequestScreenshot() => ScreenshotRequested?.Invoke();

    /// <summary>Текущая сглаженная скорость, м/с (для HUD).</summary>
    public float Speed => _velocity.Length();

    /// <summary>Камера в режиме пешехода (для HUD).</summary>
    public bool IsPedestrian => _ped;

    /// <summary>Сэмпл рельефа (Main: grid.SampleClamped; null → 0).</summary>
    public Func<float, float, float> GroundAt;

    private float _baseSpeed = 80f;
    private Vector3 _velocity = Vector3.Zero;
    /// <summary>Блокировка полёта и хоткеев на время открытого диалога поиска (Ctrl+F).</summary>
    public bool InputBlocked;

    // --- Ф17.1 (v0.86): игрок-житель (GOR_PLAYER=1) -----------------------
    /// <summary>Фильтр движения пешехода: (from,to) → исправленная точка
    /// (скольжение вдоль стен, PlayerAgentNode). null — как раньше.</summary>
    public Func<Vector3, Vector3, Vector3> PedFilter;
    /// <summary>Подтягивание камеры 3-го лица у стен: (eye,desired) → ближе к eye.</summary>
    public Func<Vector3, Vector3, Vector3> Occlude;
    /// <summary>Камера 3-го лица (V; пешеход + PlayerAgentNode).</summary>
    public bool ThirdPerson;
    /// <summary>ТС игрока: движение камеры ведёт PlayerAgentNode, своё отключено.</summary>
    public bool DriveMode;

    private float _yaw, _pitch;
    private bool _captured;
    private bool _ped;
    private Vector3 _pedPos;   // Ф17.1: якорь «глаз» пешехода (истина о теле игрока)
    private bool _flying;
    private Vector3 _flyStartPos, _flyEndPos, _flyLookAt;
    private float _flyT;

    private const float MouseSens = 0.0025f;   // рад на пиксель
    private const float SpeedMin = 5f;
    private const float SpeedMax = 3000f;
    private const float Boost = 4f;

    // --- Пешеход (v0.37): уровень глаз, скорости ходьбы/бега ---
    private const float EyeHeight = 1.7f;                 // уровень глаз, м
    private const float WalkSpeed = 5f / 3.6f;            // 5 км/ч → м/с
    private const float RunSpeed = 12f / 3.6f;            // 12 км/ч → м/с
    private const float GroundMin = 0.18f;                // не ниже зеркала моря

    public override void _UnhandledInput(InputEvent e)
    {
        if (!FlyEnabled || InputBlocked)
            return;

        switch (e)
        {
            case InputEventMouseButton mb when mb.Pressed:
                if (mb.ButtonIndex == MouseButton.Left && !_captured)
                {
                    _captured = true;
                    Input.MouseMode = Input.MouseModeEnum.Captured;
                }
                else if (mb.ButtonIndex == MouseButton.WheelUp && !_ped)
                    SetBaseSpeed(_baseSpeed * 1.3f);
                else if (mb.ButtonIndex == MouseButton.WheelDown && !_ped)
                    SetBaseSpeed(_baseSpeed / 1.3f);
                break;

            case InputEventMouseMotion mm when _captured:
                _yaw -= mm.Relative.X * MouseSens;
                _pitch = Mathf.Clamp(_pitch - mm.Relative.Y * MouseSens,
                    -Mathf.Pi / 2f + 0.01f, Mathf.Pi / 2f - 0.01f);
                Rotation = new Vector3(_pitch, _yaw, 0f);
                break;

            case InputEventKey k when k.Pressed && !k.Echo:
                if (k.Keycode == Key.Escape)
                {
                    if (_captured)
                    {
                        _captured = false;
                        Input.MouseMode = Input.MouseModeEnum.Visible;
                    }
                    else
                        GetTree().Quit();
                }
                else if (k.Keycode == Key.P)
                    ScreenshotRequested?.Invoke();
                else if (k.Keycode == Key.N && !DriveMode)
                    SetPedestrian(!_ped); // в ТС игрока (Ф17.1) N не действует
                break;
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;

        if (_flying)
        {
            _flyT = MathF.Min(1f, _flyT + dt / 0.85f);
            float ease = 1f - MathF.Pow(1f - _flyT, 3f);
            GlobalPosition = _flyStartPos.Lerp(_flyEndPos, ease);
            LookAt(_flyLookAt, Vector3.Up);
            SyncAngles();
            if (_flyT >= 1f) _flying = false;
            return;
        }

        if (InputBlocked)
            return;

        if (_ped)
        {
            if (DriveMode)
                return; // Ф17.1: в ТС игрока камеру ведёт PlayerAgentNode

            // Пешеход: WASD — ходьба/бег в плоскости взгляда (только yaw),
            // вертикаль не управляется — камера прижата к рельефу.
            if (FlyEnabled)
            {
                Vector3 dir = Vector3.Zero;
                if (Input.IsKeyPressed(Key.W)) dir -= Basis.Z;
                if (Input.IsKeyPressed(Key.S)) dir += Basis.Z;
                if (Input.IsKeyPressed(Key.A)) dir -= Basis.X;
                if (Input.IsKeyPressed(Key.D)) dir += Basis.X;
                dir.Y = 0;
                float spd = Input.IsKeyPressed(Key.Shift)
                    ? RunSpeed : WalkSpeed;
                Vector3 target = dir == Vector3.Zero
                    ? Vector3.Zero : dir.Normalized() * spd;
                // то же экспоненциальное сглаживание, что в полёте
                _velocity = _velocity.Lerp(target,
                    1f - Mathf.Exp(-10f * dt));
                // Ф17.1: движение через якорь «глаз» + коллизии (стены зданий):
                // скольжение вдоль стены, сквозь здание не пройти.
                var from = _pedPos;
                _pedPos += _velocity * dt;
                if (PedFilter != null)
                    _pedPos = PedFilter(from, _pedPos);
            }
            // Посадка на уровень глаз работает и при FlyEnabled=false —
            // чтобы GOR_PED=1 с автоматическими прогонами/GOR_POSE давал
            // кадр с уровня глаз.
            _pedPos = new Vector3(_pedPos.X, PedGround(_pedPos.X, _pedPos.Z), _pedPos.Z);
            if (ThirdPerson && Occlude != null)
            {
                // 3-е лицо: камера сзади-сверху, у стен подтягивается к глазам.
                Vector3 fwd = LookDir(_yaw, _pitch);
                Vector3 desired = _pedPos + new Vector3(0f, 0.55f, 0f) - fwd * 4.6f;
                GlobalPosition = Occlude(_pedPos, desired);
            }
            else
                GlobalPosition = _pedPos;
            return;
        }

        if (!FlyEnabled)
            return;

        // Направление относительно взгляда; вверх/вниз — мировая ось Y.
        Vector3 fdir = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) fdir -= Basis.Z;
        if (Input.IsKeyPressed(Key.S)) fdir += Basis.Z;
        if (Input.IsKeyPressed(Key.A)) fdir -= Basis.X;
        if (Input.IsKeyPressed(Key.D)) fdir += Basis.X;
        if (Input.IsKeyPressed(Key.Space)) fdir += Vector3.Up;
        if (Input.IsKeyPressed(Key.C)) fdir -= Vector3.Up;

        float mult = Input.IsKeyPressed(Key.Shift) ? Boost : 1f;
        Vector3 ftarget = fdir == Vector3.Zero
            ? Vector3.Zero
            : fdir.Normalized() * _baseSpeed * mult;

        // Экспоненциальное сглаживание: разгон и торможение без рывков.
        _velocity = _velocity.Lerp(ftarget, 1f - Mathf.Exp(-8f * dt));
        GlobalPosition += _velocity * dt;
    }

    /// <summary>Включить/выключить пешеходный режим (клавиша N, GOR_PED=1).
    /// Мгновенная посадка: Y = рельеф + 1.7 м (не ниже зеркала моря).</summary>
    public void SetPedestrian(bool on)
    {
        _ped = on;
        _velocity = Vector3.Zero;
        var p = GlobalPosition;
        float y = PedGround(p.X, p.Z);
        _pedPos = new Vector3(p.X, y, p.Z); // Ф17.1: якорь глаз синхронизируется
        GlobalPosition = _pedPos;
        GD.Print($"[cam] пешеход {(on ? "вкл" : "выкл")} (клавиша N/GOR_PED): " +
                 $"посадка y={y:F1} (глаза {EyeHeight:F1} м над рельефом)");
    }

    // --- Ф17.1 (v0.86): API игрока-жителя ---------------------------------

    /// <summary>Якорь «глаз» пешехода (истина о положении тела игрока).</summary>
    public Vector3 PedPos => _pedPos;

    /// <summary>Курс тела (yaw) для меша-плейсхолдера игрока.</summary>
    public float BodyYaw => _yaw;

    /// <summary>Единичный вектор взгляда по yaw/pitch (камера 3-го лица).</summary>
    public static Vector3 LookDir(float yaw, float pitch) =>
        new(-Mathf.Cos(pitch) * Mathf.Sin(yaw), Mathf.Sin(pitch),
            -Mathf.Cos(pitch) * Mathf.Cos(yaw));

    /// <summary>Поставить пешехода в точку (выход из ТС PlayerAgentNode).</summary>
    public void SetPedestrianAt(Vector3 eyePos)
    {
        _ped = true;
        _velocity = Vector3.Zero;
        _pedPos = eyePos;
        GlobalPosition = eyePos;
    }

    /// <summary>Погасить сглаженную скорость (переходы в/из ТС).</summary>
    public void StopMotion() => _velocity = Vector3.Zero;

    private float PedGround(float x, float z) =>
        MathF.Max(GroundAt?.Invoke(x, z) ?? 0f, GroundMin) + EyeHeight;

    /// <summary>Синхронизирует углы обзора с текущим Transform (после LookAt).</summary>
    public void SyncAngles()
    {
        Vector3 r = Rotation;
        _yaw = r.Y;
        _pitch = r.X;
    }

    /// <summary>Ф15.4: плавный перелёт камеры к выбранному объекту OSM.</summary>
    public void FlyTo(Vector3 targetPos, float viewDist = 55f, float viewHeight = 28f)
    {
        _velocity = Vector3.Zero;
        if (_ped)
        {
            Vector3 p = targetPos + new Vector3(0f, 0f, 18f);
            _pedPos = new Vector3(p.X, PedGround(p.X, p.Z), p.Z);
            GlobalPosition = _pedPos; // 1-е лицо; 3-е лицо подставится в _Process
            LookAt(targetPos + new Vector3(0f, 2f, 0f), Vector3.Up);
            SyncAngles();
            return;
        }
        _flyStartPos = GlobalPosition;
        Vector3 dir = _flyStartPos - targetPos;
        dir.Y = 0f;
        if (dir.LengthSquared() < 1f) dir = new Vector3(0f, 0f, 1f);
        else dir = dir.Normalized();
        float gy = GroundAt?.Invoke(targetPos.X, targetPos.Z) ?? targetPos.Y;
        _flyLookAt = new Vector3(targetPos.X, gy + 4f, targetPos.Z);
        _flyEndPos = new Vector3(
            targetPos.X + dir.X * viewDist,
            MathF.Max(gy + viewHeight, targetPos.Y + viewHeight),
            targetPos.Z + dir.Z * viewDist);
        _flyT = 0f;
        _flying = true;
    }

    public void ReleaseMouse()
    {
        _captured = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
    }

    private void SetBaseSpeed(float v) =>
        _baseSpeed = Mathf.Clamp(v, SpeedMin, SpeedMax);
}
