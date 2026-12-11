using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// EconomySim (Ф17.6 M5 v0.91, GDD §8.1 + §8.5 + §8.6): лёгкая экономика NPC —
/// кошельки-числа без полной бухгалтерии; траты и доходы видимы в поведении
/// (не смог оплатить проезд → пошёл пешком — уже в TransitSim, не смог оплатить
/// аренду → должник, выселение — v2). Городской бюджет — фон §8.6: выручка ОТ
/// + штрафы + налоги магазинов → содержание служб; показатели для карты/новостей,
/// не управляемый игроком бюджет. Чистые функции — самотест зовёт напрямую;
/// привязка к жителям — LivingCity.StepEconomy.
/// </summary>
public static class EconomySim
{
    // --- Цены v1 (GDD §8.5, Ейск) ------------------------------------------
    public const float BusFare = 2f;        // проезд в ОТ
    public const float LunchPrice = 12f;    // обед в столовой
    public const float RentPerWeek = 150f;  // аренда квартиры, ₡/нед
    public const float ShopTax = 40f;       // условный налог магазина, ₡/нед

    /// <summary>Зарплата смены NPC, ₡/день (§8.2 база 30–70; ночь дороже).</summary>
    public static float ShiftWage(ResShift s) => s switch
    {
        ResShift.Morning => 45f,   // 06–14
        ResShift.Day => 50f,       // 14–22
        _ => 60f,                  // Night 22–06
    };

    // --- Кошельки и траты ---------------------------------------------------
    public static float WalletSum;         // сумма кошельков всех жителей
    public static int LunchCount;          // обедов оплачено
    public static int RentPaidCount;       // домохозяйств оплатили аренду
    public static int RentDebtors;         // не смогли оплатить (§8.4)

    // --- Городской бюджет (§8.6, фон) ---------------------------------------
    public static float CityBudget;
    public static float TransitIncome;     // выручка ОТ (M3)
    public static float FinesIncome;       // штрафы полиции (M4)
    public static float TaxesIncome;       // налоги магазинов
    public static float EmsCost;           // содержание EMS-юнитов
    public static float TransitCost;       // содержание автопарка

    public static void ResetStats()
    {
        WalletSum = 0f; LunchCount = 0; RentPaidCount = 0; RentDebtors = 0;
        CityBudget = 0f; TransitIncome = 0f; FinesIncome = 0f;
        TaxesIncome = 0f; EmsCost = 0f; TransitCost = 0f;
    }

    /// <summary>Зарплата за смену — житель ушёл с работы, кошелёк вырос.</summary>
    public static float PayWage(ResShift s)
    {
        float w = ShiftWage(s);
        WalletSum += w;
        return w;
    }

    /// <summary>Обед в столовой: только в окно 12–14 ч (§8.1 — траты видимы).</summary>
    public static bool TryLunch(double tod)
    {
        if (tod < 12.0 || tod >= 14.0) return false;
        LunchCount++;
        WalletSum -= LunchPrice;
        return true;
    }

    /// <summary>Аренда раз в игровую неделю (§8.4): 150 ₡/нед с доли жильца
    /// дома. Хватит — оплата; не хватило — должник (выселение — v2).</summary>
    public static bool TryRent(ref float wallet, float share)
    {
        if (wallet >= share)
        {
            wallet -= share;
            RentPaidCount++;
            return true;
        }
        RentDebtors++;
        return false;
    }

    /// <summary>Доля аренды на жителя: 150 ₡ на всех жильцов дома.</summary>
    public static float RentShare(int householdMembers) =>
        householdMembers > 0 ? RentPerWeek / householdMembers : RentPerWeek;

    /// <summary>Перенос накопленного другими симуляциями в бюджет города.</summary>
    public static void RollUpCity(float transitRevenue, float fines)
    {
        TransitIncome += transitRevenue;
        FinesIncome += fines;
        CityBudget += transitRevenue + fines;
    }

    /// <summary>Налоги магазинов → бюджет (§8.6, условные).</summary>
    public static void CollectTax(int shops)
    {
        TaxesIncome += shops * ShopTax;
        CityBudget += shops * ShopTax;
    }

    /// <summary>Содержание EMS (₡/нед): полиция 60, скорая 70, пожарная 80.</summary>
    public static float EmsUpkeep(int police, int ambulance, int firetruck) =>
        police * 60f + ambulance * 70f + firetruck * 80f;

    /// <summary>Списание содержания служб из бюджета.</summary>
    public static void ChargeUpkeep(int police, int ambulance, int firetruck)
    {
        float c = EmsUpkeep(police, ambulance, firetruck);
        EmsCost += c;
        CityBudget -= c;
    }

    /// <summary>Содержание автопарка (₡/нед): 30 ₡ с автобуса, 10 ₡ с такси.</summary>
    public static float TransitUpkeep(int buses, int taxis) =>
        buses * 30f + taxis * 10f;

    /// <summary>Списание содержания автопарка.</summary>
    public static void ChargeTransit(int buses, int taxis)
    {
        float c = TransitUpkeep(buses, taxis);
        TransitCost += c;
        CityBudget -= c;
    }

    /// <summary>«Автопарк окупается» — показатель для карты (§8.6).</summary>
    public static bool TransitProfitable() => TransitIncome >= TransitCost;

    // --- Ф17.8 (v0.93): интерактив §7.2 — кошелёк/банк игрока, витрины -------

    /// <summary>Меню витрины, 6 товаров (§7.2 «меню 3–6», цены §8.1).</summary>
    public static readonly (string Name, float Price)[] ShopMenu =
    {
        ("вода", 2f), ("кофе", 3f), ("хлеб", 5f),
        ("пирожное", 8f), ("обед", 12f), ("сувенир", 15f),
    };

    /// <summary>Кошелёк игрока (§7.2/§8): старт как у жителя после зарплат.</summary>
    public static float PlayerWallet = 60f;

    /// <summary>Банковский счёт игрока (банкомат §7.2).</summary>
    public static float PlayerBank = 100f;

    /// <summary>Выручка витрин от покупок игрока, ₡ (налоги — §8.6 уже есть).</summary>
    public static float ShopRevenue;

    /// <summary>Счётчик покупок игрока.</summary>
    public static int Purchases;

    /// <summary>Покупка у витрины: кошелёк −цена, выручка +цена;
    /// false — не хватает ₡ (без изменений состояния).</summary>
    public static bool Purchase(float price)
    {
        if (PlayerWallet < price) return false;
        PlayerWallet -= price;
        ShopRevenue += price;
        Purchases++;
        return true;
    }

    /// <summary>Операция банкомата (§7.2: снять/положить).</summary>
    public enum AtmOp { Withdraw = 0, Deposit = 1 }

    /// <summary>Снять/положить amount ₡; false — не хватает на стороне
    /// списания (состояние не меняется).</summary>
    public static bool Atm(AtmOp op, float amount)
    {
        if (op == AtmOp.Withdraw)
        {
            if (PlayerBank < amount) return false;
            PlayerBank -= amount;
            PlayerWallet += amount;
        }
        else
        {
            if (PlayerWallet < amount) return false;
            PlayerWallet -= amount;
            PlayerBank += amount;
        }
        return true;
    }

    /// <summary>Интервал ОТ по часам (GDD §9.1: 05–07 → 20 мин; 07–09 и
    /// 17–19 пик → 10; 19–23 → 15; 23–05 → 30), мин.</summary>
    public static float TransitIntervalMin(double tod)
    {
        if (tod >= 23.0 || tod < 5.0) return 30f;
        if (tod >= 7.0 && tod < 9.0) return 10f;
        if (tod >= 17.0 && tod < 19.0) return 10f;
        if (tod >= 5.0 && tod < 7.0) return 20f;
        return 15f;
    }

    /// <summary>Спрос трафика по часам §9.1 (столбец «Трафик») — множитель
    /// спавн-пула: 05–07 → 0.7 (доставки), 07–09 и 17–19 → 1.4 (пик),
    /// 12–13 → 1.1 (обеденный всплеск), 19–23 → 0.9, 23–05 → 0.5, иначе 1.0.</summary>
    public static float TrafficDemand(double tod)
    {
        if (tod >= 23.0 || tod < 5.0) return 0.5f;
        if ((tod >= 7.0 && tod < 9.0) || (tod >= 17.0 && tod < 19.0)) return 1.4f;
        if (tod >= 5.0 && tod < 7.0) return 0.7f;
        if (tod >= 12.0 && tod < 13.0) return 1.1f;
        if (tod >= 19.0 && tod < 23.0) return 0.9f;
        return 1.0f;
    }

    // Ф17.13 (v0.98, GDD §13.2-сценарий 2): дождь во вторник — «в кафе
    // цены +10 %»; витрина кафе применяет CafePrice к базовой цене
    public static bool RainMarkup;
    public static float CafePrice(float basePrice) => RainMarkup ? basePrice * 1.1f : basePrice;

    /// <summary>Такси-спрос §9.1: ночь 23–05 — «такси-доминант» → ×2.</summary>
    public static float TaxiDemand(double tod) =>
        (tod >= 23.0 || tod < 5.0) ? 2.0f : 1.0f;

    /// <summary>Множитель пула ОТ от интервала §9.1: 10 мин → 1.5 (пик),
    /// 20 → 0.8 (раннее утро), 30 → 0.5 (ночь), 15 → 1.0 (день/вечер).</summary>
    public static float BusPoolFactor(double tod) =>
        TransitIntervalMin(tod) switch
        {
            10f => 1.5f,
            20f => 0.8f,
            30f => 0.5f,
            _ => 1.0f,
        };

    /// <summary>Короткое имя окна суточного цикла §9.1 (для ленты города).</summary>
    public static string DemandWindowName(double tod)
    {
        if (tod >= 23.0 || tod < 5.0) return "Ночь: такси-доминант, ОТ 30 мин";
        if (tod >= 7.0 && tod < 9.0) return "Пик: трафик +40 %, ОТ 10 мин";
        if (tod >= 17.0 && tod < 19.0) return "Вечерний пик: трафик +40 %, ОТ 10 мин";
        if (tod >= 5.0 && tod < 7.0) return "Утро: доставки, ОТ 20 мин";
        if (tod >= 12.0 && tod < 13.0) return "Обеденный всплеск";
        if (tod >= 19.0 && tod < 23.0) return "Вечер: досуг, ОТ 15 мин";
        return "Рабочий день";
    }

    /// <summary>Сброс состояния игрока (самотест между сценариями).</summary>
    public static void ResetPlayer()
    {
        PlayerWallet = 60f;
        PlayerBank = 100f;
        ShopRevenue = 0f;
        Purchases = 0;
    }
}
