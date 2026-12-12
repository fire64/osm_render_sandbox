using Godot;

/// <summary>
/// Ф17.18 (v0.103, GDD §8.2): смена «курьер» — доставки по адресам
/// (пешком или на ТС), оценка «количество в срок». Оплата за посылку
/// 4 ₡ + 1 ₡/км, бонус «в срок» 25 % посылки, база смены 35 ₡ (§8.2).
/// Чистая логика (без сцены) — самотест зовёт напрямую; ввод/HUD/
/// маркеры — LivingCity.StepCourierJob.
/// </summary>
public enum ParcelState { Idle, ToPickup, Carrying }

public sealed class ParcelOrder
{
    public int Id;
    public Vector2 Pickup, Drop;      // мировые XZ (отправитель / адрес)
    public float DistanceM;           // маршрутное расстояние (оплата)
    public float Pay;                 // PerDrop + PerKm·км
    public double DeadlineHours;      // «в срок» = доставить до этого часа
    public ParcelState State = ParcelState.Idle;
}

public sealed class CourierShift
{
    public bool Active;
    public double StartHours;
    public int Issued, Accepted, Delivered, Expired, OnTime, Late;
    public float PaySum, BonusSum;
    public ParcelOrder Current;       // активная посылка (одна за раз, v1)
}

public static class CourierShiftSim
{
    public const float PerDrop = 4f;      // оплата за посылку (v1, §8.2)
    public const float PerKm = 1f;        // + 1 ₡/км (дальность адреса)
    public const float ShiftBase = 35f;   // §8.2: база смены курьера
    public const float BonusFrac = 0.25f; // бонус «в срок» = 25 % посылки

    public static float Pay(float distM) => PerDrop + PerKm * distM / 1000f;

    /// <summary>Оценка времени доставки: городские ~6 м/с ×1.5 запас,
    /// минута на забор посылки и 5 минут на подъезд к отправителю.
    /// Реальные секунды → игровые часы (§11.3: 1 с = 1 игровая минута,
    /// урок Ф17.17 — секунды/60, не /3600).</summary>
    public static double EstimateHours(float distM) =>
        (distM / 6f * 1.5f + 60f + 300f) / 60.0;

    public static ParcelOrder MakeOrder(int id, Vector2 pickup, Vector2 drop,
        double hours)
    {
        float d = pickup.DistanceTo(drop);
        return new ParcelOrder
        {
            Id = id,
            Pickup = pickup,
            Drop = drop,
            DistanceM = d,
            Pay = Pay(d),
            DeadlineHours = hours + EstimateHours(d),
        };
    }

    /// <summary>Взять заказ (телефон): одна активная посылка за раз (v1).</summary>
    public static bool Accept(CourierShift sh, ParcelOrder o, double hours)
    {
        if (sh == null || o == null || !sh.Active || sh.Current != null)
            return false;
        o.State = ParcelState.ToPickup;
        sh.Current = o;
        sh.Accepted++;
        return true;
    }

    /// <summary>Забрал посылку (E у отправителя) — несу к адресу.</summary>
    public static bool TakeParcel(CourierShift sh)
    {
        if (sh?.Current is not { State: ParcelState.ToPickup }) return false;
        sh.Current.State = ParcelState.Carrying;
        return true;
    }

    /// <summary>Доставил (E у адреса): оплата + бонус «в срок».
    /// Возвращает (оплата, бонус, вовремя); при пустой смене — нули.</summary>
    public static (float Pay, float Bonus, bool OnTime) Deliver(
        CourierShift sh, double hours)
    {
        if (sh?.Current is not { State: ParcelState.Carrying } o)
            return (0f, 0f, false);
        bool onTime = hours <= o.DeadlineHours;
        float bonus = onTime ? o.Pay * BonusFrac : 0f;
        if (onTime) sh.OnTime++; else sh.Late++;
        sh.PaySum += o.Pay;
        sh.BonusSum += bonus;
        sh.Delivered++;
        sh.Current = null;
        return (o.Pay, bonus, onTime);
    }

    /// <summary>Просрочка: посылка висит «не забрана» дольше окна — заказ
    /// уходит. Возвращает число просроченных (0 или 1, v1).</summary>
    public static int ExpireStale(CourierShift sh, double hours)
    {
        if (sh?.Current is { State: ParcelState.ToPickup } o &&
            hours > o.DeadlineHours)
        {
            sh.Current = null;
            sh.Expired++;
            return 1;
        }
        return 0;
    }

    /// <summary>Закрытие смены: база 35 ₡ (§8.2) — оплаты и бонусы уже
    /// начислены по ходу. Итог смены, Active=false; повтор — 0.</summary>
    public static float EndShift(CourierShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
