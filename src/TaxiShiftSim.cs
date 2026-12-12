using System;
using Godot;

/// <summary>
/// Ф17.16 (v0.101, GDD §8.2/§5.7/§8.5): смена «таксист» — заказы на телефон,
/// тариф 5 ₡ + 2 ₡/км, оценка по времени («вовремя») и гладкости (резкие
/// торможения), база смены 40 ₡ + бонусы. Чистая логика (без сцены) —
/// самотест зовёт напрямую; ввод/камера/HUD — PlayerAgentNode/LivingCity.
/// </summary>
public enum TaxiRideState { Idle, ToPickup, Aboard, ToDrop }

public sealed class TaxiOrder
{
    public int Id;
    public Vector2 Pickup, Drop;      // мировые XZ
    public float DistanceM;           // маршрутное расстояние (оценка/тариф)
    public float Fare;                // BaseFare + PerKm·км (§8.5)
    public double DeadlineHours;      // «вовремя» = высадка до этого часа
    public TaxiRideState State = TaxiRideState.Idle;
}

public sealed class TaxiShift
{
    public bool Active;
    public double StartHours;
    public int Issued, Accepted, Delivered, Expired;
    public int OnTime, Smooth;        // качество смены (§8.2: время + комфорт)
    public float FaresSum, BonusSum;
    public int HarshBrakes;           // за текущую поездку (гасит «гладко»)
    public TaxiOrder Current;         // активный заказ (один за раз, v1)
    public double RideStartHours;
    public float OdometerM;           // Ф17.21: пробег за смену (одометр)
    public float RideM;               // Ф17.21: пройдено в текущей поездке
}

public static class TaxiShiftSim
{
    public const float BaseFare = 5f;     // §8.5: такси 5 ₡ + 2 ₡/км
    public const float PerKm = 2f;
    public const float ShiftBase = 40f;   // §8.2: база смены таксиста
    public const float BonusFrac = 0.25f; // бонус «вовремя» = 25 % тарифа
    public const float SmoothTip = 1f;    // чай «гладко» (0 резких торможений)
    public const float EveningMult = 1.25f; // вечер 19–23 (§9.1 «вечерний»)
    public const float NightMult = 1.5f;    // ночь 23–05 (§13.1 «ночные смены дороже»)

    public static float Fare(float distM) => BaseFare + PerKm * distM / 1000f;

    /// <summary>Ф17.20: мультипликатор тарифа по часам суток — §13.1
    /// «ночные смены дороже»: вечер 19–23 ×1.25, ночь 23–05 ×1.5 (значения
    /// — решение v1, в GDD мультипликатор не задан). День 05–19 — без
    /// надбавки. Закреплено за заказом при выдаче (MakeOrder).</summary>
    public static float TariffMult(double hours)
    {
        double h = ((hours % 24.0) + 24.0) % 24.0;
        if (h >= 23.0 || h < 5.0) return NightMult;
        if (h >= 19.0) return EveningMult;
        return 1f;
    }

    /// <summary>Метка тарифа для HUD/лога: «×1.25»/«×1.5», днём — пусто.</summary>
    public static string MultLabel(double hours)
    {
        float m = TariffMult(hours);
        return m > 1f ? $" ×{m:0.##}" : "";
    }

    /// <summary>Ф17.21: таксометр — текущий счёт поездки. Считается
    /// пропорционально пройденному (от 0 до тарифа заказа, включая
    /// вечерний/ночной множитель — он уже в Fare), на переезде после
    /// адреса счёт не растёт (cap = Fare). Поездка не начата (RideM
    /// ≤ 0.5 м) — счёт 0.</summary>
    public static float MeterFare(TaxiOrder o, float rideM)
    {
        if (o == null || rideM <= 0.5f) return 0f;
        float frac = Math.Clamp(rideM / MathF.Max(o.DistanceM, 1f), 0f, 1f);
        return o.Fare * frac;
    }

    /// <summary>Ф17.21: интегратор пробега (за кадр, скорость × dt).
    /// Одометр смены растёт всегда; счёт поездки — только с пассажиром
    /// (Aboard). Возвращает текущий счёт для HUD.</summary>
    public static float DriveMeters(TaxiShift sh, float distM)
    {
        if (sh == null || distM <= 0f) return 0f;
        sh.OdometerM += distM;
        if (sh.Current is { State: TaxiRideState.Aboard })
            sh.RideM += distM;
        return MeterFare(sh.Current, sh.RideM);
    }

    /// <summary>Оценка времени поездки: городские ~10 м/с с запасом 1.5×
    /// плюс минута на посадку (часы игрового времени).</summary>
    public static double EstimateHours(float distM) =>
        distM / 10f * 1.5 / 3600.0 + 1.0 / 60.0;   // сек → часы

    public static TaxiOrder MakeOrder(int id, Vector2 pickup, Vector2 drop,
        double hours)
    {
        float d = pickup.DistanceTo(drop);
        return new TaxiOrder
        {
            Id = id,
            Pickup = pickup,
            Drop = drop,
            DistanceM = d,
            // Ф17.20: тариф закреплён при выдаче заказа (ночь ×1.5, вечер ×1.25)
            Fare = Fare(d) * TariffMult(hours),
            // окно: оценка поездки + 5 минут на подъезд к пассажиру
            DeadlineHours = hours + EstimateHours(d) + 5.0 / 60.0,
        };
    }

    /// <summary>Взять заказ (телефон): один активный за раз (v1).</summary>
    public static bool Accept(TaxiShift sh, TaxiOrder o, double hours)
    {
        if (sh == null || o == null || !sh.Active || sh.Current != null)
            return false;
        o.State = TaxiRideState.ToPickup;
        sh.Current = o;
        sh.Accepted++;
        sh.RideStartHours = hours;
        sh.RideM = 0f;                    // Ф17.21: счёт поездки с нуля
        return true;
    }

    /// <summary>Пассажир сел (E у точки посадки) — едем к адресу.</summary>
    public static bool ArrivePickup(TaxiShift sh)
    {
        if (sh?.Current is not { State: TaxiRideState.ToPickup }) return false;
        sh.Current.State = TaxiRideState.Aboard;
        return true;
    }

    /// <summary>Высадка (E у адреса): тариф + бонусы, оценка по времени
    /// и гладкости. Возвращает (тариф, бонус, вовремя); при пустой смене — нули.</summary>
    public static (float Fare, float Bonus, bool OnTime) ArriveDrop(
        TaxiShift sh, double hours)
    {
        if (sh?.Current is not { State: TaxiRideState.Aboard })
            return (0f, 0f, false);
        var o = sh.Current;
        bool onTime = hours <= o.DeadlineHours;
        float bonus = 0f;
        if (onTime)
        {
            bonus += o.Fare * BonusFrac;
            sh.OnTime++;
        }
        if (sh.HarshBrakes == 0)
        {
            bonus += SmoothTip;
            sh.Smooth++;
        }
        sh.FaresSum += o.Fare;
        sh.BonusSum += bonus;
        sh.Delivered++;
        sh.Current = null;
        sh.HarshBrakes = 0;
        sh.RideM = 0f;                    // Ф17.21: поездка завершена
        return (o.Fare, bonus, onTime);
    }

    /// <summary>Просрочка: заказ висит без пассажира дольше окна — уходит.
    /// Возвращает число просроченных (0 или 1, v1).</summary>
    public static int ExpireStale(TaxiShift sh, double hours)
    {
        if (sh?.Current is { State: TaxiRideState.ToPickup } o &&
            hours > o.DeadlineHours)
        {
            sh.Current = null;
            sh.Expired++;
            return 1;
        }
        return 0;
    }

    /// <summary>Закрытие смены: база 40 ₡ (§8.2) — тарифы и бонусы уже
    /// начислены по ходу. Итог смены, Active=false.</summary>
    public static float EndShift(TaxiShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
