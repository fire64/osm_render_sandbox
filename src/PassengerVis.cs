using System;
using Godot;

/// <summary>
/// Ф17.19 (v0.104, GDD §4.5): 3D-пассажиры смен игрока — таксист: пассажир
/// стоит у точки посадки, после посадки сидит в кабине (кабина/окна ТС
/// полупрозрачны — пассажир виден); автобусник: вошедшие пассажиры стоят
/// в салоне (до PaxMaxVisible). Меши — силуэты жителей (GetPedestrianMesh).
/// Константы/хелперы чистые — самотест проверяет геометрию посадки.
/// </summary>
public static class PassengerVis
{
    public const float SeatScale = 0.8f;   // сидящий: рост 1.64·0.8 = 1.31 м
    public const float SeatY = 0.05f;      // основание сидящего (кабина 0.87–1.37)
    public const float BusPaxY = 0.55f;    // пол салона автобуса (кузов 0.25–2.65)
    public const int PaxMaxVisible = 6;    // видимых пассажиров в салоне (v1)

    /// <summary>Место пассажира в кабине ТС (локально, Root): правый борт
    /// (+X), передний ряд; водитель слева (левый руль §5.9).</summary>
    public static readonly Vector3 CarSeat = new(0.45f, SeatY, 0.15f);

    // Места стоя в салоне автобуса: два борта, к окнам (кузов z −4.75…4.75)
    private static readonly Vector3[] BusPaxSlots =
    {
        new(-0.6f, BusPaxY, 2.6f), new(0.6f, BusPaxY, 2.6f),
        new(-0.6f, BusPaxY, 0.9f), new(0.6f, BusPaxY, 0.9f),
        new(-0.6f, BusPaxY, -0.8f), new(0.6f, BusPaxY, -0.8f),
    };

    public static Vector3 BusSlot(int i) =>
        BusPaxSlots[Math.Clamp(i, 0, BusPaxSlots.Length - 1)];

    public static int BusSlotCount => BusPaxSlots.Length;

    /// <summary>Видимых вошедших пассажиров: первые N из Boarded.</summary>
    public static int VisiblePax(int boarded) =>
        Math.Clamp(boarded, 0, PaxMaxVisible);

    /// <summary>Сидящий помещается в кабину: голова на 1.64·0.8 = 1.31 м
    /// над основанием → ≤ 1.37 (крыша кабины) — видно сквозь стекло,
    /// не торчит сквозь крышу.</summary>
    public static bool SeatFitsCabin() => SeatY + 1.64f * SeatScale <= 1.37f;

    /// <summary>Пассажир-силуэт: seated — сжат в посадку (Scale), стоящий —
    /// в полный рост. Цвет — дефолтный меша (к expects белая куртка).</summary>
    public static MeshInstance3D Make(int variant, bool seated)
    {
        var mesh = LivingCity.GetPedestrianMesh(Math.Clamp(variant, 0, 3));
        float s = seated ? SeatScale : 1f;
        return new MeshInstance3D
        {
            Mesh = mesh,
            Scale = new Vector3(s, s, s),
        };
    }

    /// <summary>Повернуть силуэт «лицом» по fwd (плоскость XZ):
    /// identity у меша — взгляд вдоль −Z, как у ТС/жителей.</summary>
    public static Basis FaceBasis(Vector2 fwd) =>
        LivingCity.BuildVehicleBasis(new Vector3(fwd.X, 0f, fwd.Y));
}
