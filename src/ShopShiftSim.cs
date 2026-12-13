using Godot;
using GodotOsmRender;   // EconomySim.ShopMenu (цены §8.1)

/// <summary>
/// Ф17.26 (v0.111, GDD §8.2/§8.1/§4.5): смена «продавец» —
/// «смена в магазине (витрина)», оценка «касса за смену», база 30 ₡
/// (§8.2). Игрок за кассой (интерактив «shop» города или витрина у
/// места старта — решение v1, POI-магазины редки), покупатели-педы
/// приходят по одному (визуал PassengerVis — §4.5), терпение 25 с →
/// ушли без покупки; обслуживание 4 с у кассы [E]; товар случайный из
/// EconomySim.ShopMenu (цены §8.1: вода 2 … сувенир 15 ₡). Касса —
/// выручка витрины за смену (НЕ зарплата: игрок получает базу 30 ₡ +
/// бонус «оживлённая витрина» 25 % при кассе ≥ 150 ₡ — решения v1,
/// GDD пороги не задаёт). Очередь ≤ 3 (v1). Чистая логика (без сцены)
/// — самотест зовёт напрямую; спавн/позиции/HUD —
/// LivingCity.StepShopJob.
/// </summary>
public sealed class ShopCustomer
{
    public int Id;
    public double PatienceT;          // с в очереди/на подходе
    public bool Left;                 // ушёл без покупки (повтор — не считается)
}

public sealed class ShopShift
{
    public bool Active;
    public double StartHours;
    public int Served, Walked;        // «касса за смену» §8.2
    public float Cash, PaySum;        // выручка витрины / выплаты игроку
    public ShopCustomer Serving;      // покупатель у кассы (1 за раз)
    public float SaleT;               // прогресс обслуживания, с
}

public static class ShopShiftSim
{
    public const float ShiftBase = 30f;      // §8.2: база смены продавца
    public const float BonusFrac = 0.25f;    // бонус «оживлённая витрина»
    public const float GoodCash = 150f;      // касса ≥ 150 ₡ — бонус (v1)
    public const float SaleSec = 4f;         // обслуживание у кассы (v1)
    public const double PatienceSec = 25.0;  // терпение покупателя (v1)
    public const int QueueMax = 3;           // очередь на подходе (v1)

    public static ShopCustomer MakeCustomer(int id) => new()
    {
        Id = id,
        PatienceT = 0.0,
    };

    /// <summary>Покупатель дошёл до кассы: встаёт на обслуживание, если
    /// касса свободна и смена активна; иначе — отказ (очередь занята).
    /// Терпение тикает и на подходе — не дошёл за PatienceSec, ушёл.</summary>
    public static bool BeginSale(ShopShift sh, ShopCustomer c)
    {
        if (sh == null || c == null || !sh.Active || sh.Serving != null)
            return false;
        sh.Serving = c;
        sh.SaleT = 0f;
        return true;
    }

    /// <summary>Шаг очереди за кадр: терпение покупателя. true — терпение
    /// кончилось, покупатель уходит без покупки (вызывающий снимает педа
    /// и зовёт WalkOff). Обслуживаемый терпение не тикает.</summary>
    public static bool StepPatience(ShopCustomer c, float dt)
    {
        if (c == null || dt <= 0f) return false;
        c.PatienceT += dt;
        return c.PatienceT >= PatienceSec;
    }

    /// <summary>Шаг обслуживания за кадр. true — продажа готова (зовите
    /// Sell).</summary>
    public static bool StepSale(ShopShift sh, float dt)
    {
        if (sh?.Serving == null || dt <= 0f) return false;
        sh.SaleT += dt;
        return sh.SaleT >= SaleSec;
    }

    /// <summary>Продажа: случайный товар из EconomySim.ShopMenu (§8.1) —
    /// касса += цена, Served++. Возвращает (имя, цена); касса возвращает
    /// нули при пустой смене.</summary>
    public static (string Name, float Price) Sell(ShopShift sh)
    {
        if (sh?.Serving == null) return ("", 0f);
        var menu = EconomySim.ShopMenu;
        int n = GD.RandRange(0, menu.Length - 1);
        var item = menu[n];
        sh.Cash += item.Price;
        sh.Served++;
        sh.Serving = null;
        sh.SaleT = 0f;
        return (item.Name, item.Price);
    }

    /// <summary>Покупатель ушёл без покупки (терпение истекло).
    /// true — учтён (повтор и обслуживаемый — не считаются).</summary>
    public static bool WalkOff(ShopShift sh, ShopCustomer c)
    {
        if (sh == null || c == null || !sh.Active || c.Left ||
            sh.Serving == c)
            return false;
        c.Left = true;
        sh.Walked++;
        return true;
    }

    /// <summary>Бонус «оживлённая витрина»: касса ≥ GoodCash за смену →
    /// 25 % базы (решение v1). До закрытия — 0.</summary>
    public static float Bonus(ShopShift sh) =>
        sh is { Active: false } && sh.Cash >= GoodCash
            ? ShiftBase * BonusFrac : 0f;

    /// <summary>Закрытие смены: база 30 ₡ (§8.2); выплаты игроку
    /// начисляются вызывающим (база + бонус). Повтор — 0.</summary>
    public static float EndShift(ShopShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
