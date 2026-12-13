using Godot;
using System;
using GodotOsmRender;   // EmsSim.DesescalateSeconds / шкалы штрафов и юнитов §6.2

/// <summary>
/// Ф17.27-28 (v0.112–v0.113, GDD §6.2/§UI): ЛИЧНЫЙ реестр розыска игрока
/// (городской EmsSim.WantedLevel остаётся за NPC-миром, см. комментарий у
/// поля). v2 — полная лестница 0–6 звёзд. Триггеры §6.2: 1★ «мелочь:
/// удар, вандализм, неуплата» — в живой игре: угон (F на чужом,
/// «сигнализация → шанс мгновенного звезда 1», шанс 40 % — GDD цифру не
/// задаёт) и неуплата штрафа (долг → +1 звезда при следующей встрече с
/// полицией); удар/вандализм — API готов (PlayerOffense), живой хук v2
/// (в трафике нет пешеходов/вандализма). «Повтор» — каждое нарушение при
/// активном розыске +1 звезда (вплоть до 6★). Ответ города (шкалы
/// EmsSim): штраф 40 ₡×звёзды (1–3★) / 150 ₡×звёзды (4–6★), патрулей —
/// EmsSim.PoliceUnitsFor, спецподразделение с 5★ — EmsSim.SwatUnitsFor,
/// шанс задержания 50/70/90/95 %; арест 4–6★ → конфискация ТС +
/// «участок (amenity=police): … время (телепорт с пропуском часов)» —
/// 2 ч. Деэскалация «скрылся из видимости N=30 с (×2 за каждые +1
/// звезду)» — формула EmsSim.DesescalateSeconds (1★ 30 с … 6★ 960 с).
/// Чистая логика (без сцены) — самотест зовёт напрямую; патруль/HUD/демо
/// — LivingCity.StepWanted.
/// </summary>
public sealed class PlayerWanted
{
    public int Stars;                 // 0–6 (§6.2)
    public double HideT;              // вне видимости патрулей, с
    public int UnpaidCount;           // неуплаты (долги)
    public float UnpaidSum;           // сумма долга, ₡
    public int OffensesTotal;         // нарушений за жизнь розыска
    public bool Chased;               // ≥2★ — преследование (§6.2)
}

/// <summary>Нарушения игрока (§6.2 «мелочь»); живой хук v1 — Theft.</summary>
public enum PlayerOffense { Hit = 0, Theft = 1, Unpaid = 2, Crash = 3 }

public static class WantedSim
{
    public const int MaxStars = 6;             // §6.2: 0–6 звёзд
    public const float SignalChance = 0.40f;   // угон: шанс звезды (v1)
    public const float ShoutWindowSec = 10f;   // окно подчинения [E]
    public const float ArrestHoursSkip = 2f;   // участок: пропуск часов

    /// <summary>Штраф по звёздам (шкала EmsSim §6.2: 1–3★ мелочь —
    /// 40 ₡×звёзды, 4–6★ тяжёлый криминал — 150 ₡×звёзды).</summary>
    public static float FineFor(int stars) =>
        stars <= 3 ? 40f * stars : 150f * stars;

    /// <summary>Шанс задержания при настижении (шкала EmsSim:
    /// 1★ 50 %, 2★ 70 %, 3★ 90 %, 4–6★ 95 %).</summary>
    public static int TakedownChanceFor(int stars) => stars switch
    {
        1 => 50, 2 => 70, >= 4 => 95, _ => 90,
    };

    /// <summary>Нарушение: +1 звезда; «сигнализация» угона — шанс 40 %
    /// (rollSignal=false — нарушение без розыгрыша, напр. удар). При
    /// потолке 6★ звёзды не растут, преследование сохраняется, таймер
    /// деэскалации сброшен. false — не зарегистрировано (сигнализация не
    /// сработала / потолок).</summary>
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
        if (w.Stars >= 2) w.Chased = true;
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
            if (w.Stars >= 2) w.Chased = true;
        }
        w.HideT = 0.0;
        return FineFor(Math.Max(w.Stars, 1));
    }

    /// <summary>Подчинение ([E] в окне): штраф платёжеспособен — списан;
    /// нет — неуплата (долг, §6.2 «штрафы списываются с кошелька;
    /// неуплата повышает розыск»). Розыск 0.</summary>
    public static (float Fine, bool Paid) Comply(PlayerWanted w,
        float wallet)
    {
        float fine = FineFor(Math.Max(w.Stars, 1));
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
        w.Stars = Math.Max(w.Stars, 2);
        w.Chased = true;
        w.HideT = 0.0;
    }

    /// <summary>Ф17.30 (v0.115, §6.2 v4 «сон дома — сброс до 0»): ночёвка
    /// дома снимает розыск полностью, но не под носом у полиции — при
    /// активном преследовании сон недоступен. Возвращает пропускаемые
    /// игровые часы (ночь ≈ 8 ч); 0 — сон сейчас невозможен.</summary>
    public static float SleepHome(PlayerWanted w)
    {
        if (w.Chased || w.Stars == 0) return 0f;
        w.Stars = 0;
        w.Chased = false;
        w.HideT = 0.0;
        return 8f;
    }

    /// <summary>Ф17.30: ДТП с побегом — нарушение, если удар пришёлся на
    /// ходу (скорость игрока > 10 м/с ≈ 36 км/ч); лёгкий тычок при
    /// парковке/пробке — не нарушение (§6.2 «ДТП с побегом»).</summary>
    public static bool CrashIsOffense(float playerSpeedMps)
        => playerSpeedMps > 10f;

    /// <summary>Задержание при настижении: шанс TakedownChanceFor
    /// (шкала EmsSim). При успехе — штраф (платёжеспособен → списан,
    /// нет → долг) и розыск 0; арест 4–6★ — конфискация ТС + пропуск
    /// 2 ч на участке (§6.2 «задержание», масштаб EmsSim).
    /// false — патруль упустил (звёзды и преследование сохраняются).</summary>
    public static (bool Caught, float Fine, bool Confiscated,
        float HoursSkip) TryTakeDown(PlayerWanted w, float wallet,
        uint rng)
    {
        bool ok = (int)((rng >> 16) % 100u) <
                  TakedownChanceFor(Math.Max(w.Stars, 1));
        if (!ok) return (false, 0f, false, 0f);
        int starsWas = Math.Max(w.Stars, 1);
        var (fine, _) = Comply(w, wallet);   // (Fine, Paid) — штраф первым
        bool conf = starsWas >= 4;
        return (true, fine, conf, conf ? ArrestHoursSkip : 0f);
    }

    /// <summary>Шаг деэскалации (§6.2): вне видимости патрулей таймер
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
            w.Chased = w.Stars >= 2;
            w.HideT = 0.0;
            return true;
        }
        return false;
    }
}
