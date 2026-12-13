using Godot;
using System;
using GodotOsmRender;   // EmsSim.DesescalateSeconds / шкала штрафов §6.2

/// <summary>
/// Ф17.27 (v0.112, GDD §6.2/§UI): ЛИЧНЫЙ реестр розыска игрока (v1 —
/// звёзды 0–2; городской EmsSim.WantedLevel остаётся за NPC-миром, см.
/// комментарий у поля). Триггеры §6.2: 1★ «мелочь: удар, вандализм,
/// неуплата» — в v1 живой хук: угон (F на чужом, «сигнализация → шанс
/// мгновенного звезда 1», шанс 40 % — GDD цифру не задаёт) и неуплата
/// штрафа (долг → +1 звезда при следующей встрече с полицией); удар/
/// вандализм — API готов (PlayerOffense), живой хук v2 (в трафике нет
/// пешеходов/вандализма). «Повтор/побег пешком» → 2★ преследование.
/// Ответ города: ближайший патруль — окрик (окно 10 с подчиниться [E]:
/// штраф 40 ₡×звёзды — шкала EmsSim для 1–3★), игнор → побег 2★,
/// настижение — задержание (шанс 70 % — шкала EmsSim 2★). Деэскалация
/// «скрылся из видимости N=30 с (×2 за каждые +1 звезду)» — формула
/// EmsSim.DesescalateSeconds. Чистая логика (без сцены) — самотест зовёт
/// напрямую; патруль/HUD/демо — LivingCity.StepWanted.
/// </summary>
public sealed class PlayerWanted
{
    public int Stars;                 // 0–2 (v1; GDD 0–6 — v2)
    public double HideT;              // вне видимости патруля, с
    public int UnpaidCount;           // неуплаты (долги)
    public float UnpaidSum;           // сумма долга, ₡
    public int OffensesTotal;         // нарушений за жизнь розыска
    public bool Chased;               // 2★ — преследование (§6.2)
}

/// <summary>Нарушения игрока (§6.2 «мелочь»); живой хук v1 — Theft.</summary>
public enum PlayerOffense { Hit = 0, Theft = 1, Unpaid = 2 }

public static class WantedSim
{
    public const float FinePerStar = 40f;      // §6.2-шкала EmsSim (1–3★)
    public const int MaxStars = 2;             // v1: 0–2 (GDD 0–6 — v2)
    public const float SignalChance = 0.40f;   // угон: шанс звезды (v1)
    public const float ShoutWindowSec = 10f;   // окно подчинения [E]
    public const float TakedownChance = 0.70f; // 2★ настижение (EmsSim)

    /// <summary>Нарушение: +1 звезда; «сигнализация» угона — шанс 40 %
    /// (rollSignal=false — нарушение без розыгрыша, напр. удар). При
    /// потолке v1 (2★) — звёзды не растут, преследование сохраняется,
    /// таймер деэскалации сброшен. false — не зарегистрировано
    /// (сигнализация не сработала / потолок).</summary>
    public static bool AddOffense(PlayerWanted w, PlayerOffense kind,
        bool rollSignal, uint rng)
    {
        if (w == null) return false;
        if (kind == PlayerOffense.Theft && rollSignal &&
            (int)((rng >> 16) % 100u) >= (int)(SignalChance * 100f))
            return false;
        w.OffensesTotal++;
        w.HideT = 0.0;
        if (w.Stars >= MaxStars) { w.Chased = true; return false; }
        w.Stars++;
        if (w.Stars >= MaxStars) w.Chased = true;
        return true;
    }

    /// <summary>Окрик патруля (§6.2 «ближайший патруль: окрик/штраф»):
    /// неуплата прежних штрафов повышает розыск (+1 звезда при следующей
    /// встрече — §6.2). Возвращает сумму штрафа при подчинении.</summary>
    public static float Shout(PlayerWanted w)
    {
        if (w.UnpaidCount > 0 && w.Stars < MaxStars)
        {
            w.Stars++;
            if (w.Stars >= MaxStars) w.Chased = true;
        }
        w.HideT = 0.0;
        return FinePerStar * Math.Max(w.Stars, 1);
    }

    /// <summary>Подчинение ([E] в окне): штраф платёжеспособен — списан;
    /// нет — неуплата (долг, §6.2 «штрафы списываются с кошелька;
    /// неуплата повышает розыск»). Розыск 0.</summary>
    public static (float Fine, bool Paid) Comply(PlayerWanted w,
        float wallet)
    {
        float fine = FinePerStar * Math.Max(w.Stars, 1);
        bool paid = wallet >= fine;
        if (!paid) { w.UnpaidCount++; w.UnpaidSum += fine; }
        w.Stars = 0;
        w.Chased = false;
        w.HideT = 0.0;
        return (fine, paid);
    }

    /// <summary>Побег от окрика (окно 10 с истекло без [E]) — «побег
    /// пешком» §6.2 → 2★ преследование.</summary>
    public static void Flee(PlayerWanted w)
    {
        w.Stars = MaxStars;
        w.Chased = true;
        w.HideT = 0.0;
    }

    /// <summary>Задержание при настижении (2★): шанс 70 % (шкала
    /// EmsSim 2★). true — штраф списан/долг, розыск 0; false — патруль
    /// упустил (звёзды и преследование сохраняются).</summary>
    public static (bool Caught, float Fine) TryTakeDown(PlayerWanted w,
        float wallet, uint rng)
    {
        bool ok = (int)((rng >> 16) % 100u) < (int)(TakedownChance * 100f);
        if (!ok) return (false, 0f);
        var (fine, _) = Comply(w, wallet);   // (Fine, Paid) — штраф первым
        return (true, fine);
    }

    /// <summary>Шаг деэскалации (§6.2): вне видимости патруля таймер
    /// копится, по 30 с ×2^(звёзды-1) — звезда вниз; видимость сбрасывает.
    /// true — звезда снята.</summary>
    public static bool StepHide(PlayerWanted w, float dt, bool visible)
    {
        if (w == null || w.Stars <= 0)
        {
            if (w != null) w.HideT = 0.0;
            return false;
        }
        if (visible) { w.HideT = 0.0; return false; }
        w.HideT += dt;
        if (w.HideT >= EmsSim.DesescalateSeconds(w.Stars))
        {
            w.Stars--;
            w.Chased = w.Stars >= MaxStars;
            w.HideT = 0.0;
            return true;
        }
        return false;
    }
}
