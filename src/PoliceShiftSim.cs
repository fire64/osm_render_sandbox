using Godot;

/// <summary>
/// Ф17.25 (v0.110, GDD §8.2/§6.2/§6.6/§5.8): смена «полицейский» —
/// «патруль + вызовы диспетчера», оценка «задержания/штрафы», база
/// 60 ₡ (§8.2). Диспетчер 02 отдаёт Fight-инцидент города (EmsSim —
/// драка: 1★ «мелочь → ближайший патруль: окрик/штраф» §6.2), игрок в
/// тёмно-синем ТС (§5.8) подъезжает: задержание из ТС в радиусе 12 м,
/// 15 с; задержание начато ≤ 45 с с принятия вызова — бонус
/// «оперативно» 25 % (решения v1 — GDD цену и пороги не задаёт).
/// Каждый арест сопровождается штрафом нарушителю (§6.2/§6.6 — счётчик
/// Fines; городская статистика EmsSim.ArrestsTotal/FineMoney — розыск
/// самого игрока — не трогается). NPC-патруль ведёт ту же гонку
/// (на месте 120 с) — разнял первым → Missed, без оплаты. Theft —
/// лестница розыска §6.2, v2. Чистая логика (без сцены) — самотест
/// зовёт напрямую; ввод/HUD/маркер — LivingCity.StepPoliceJob.
/// </summary>
public sealed class PoliceCall
{
    public int Id;
    public Vector3 Pos;               // мировая точка вызова (дорога)
    public int IncidentId = -1;       // связь с EmsSim.Incident (-1 — демо)
}

public sealed class PoliceShift
{
    public bool Active;
    public double StartHours;
    public int Issued, Arrests, Missed, Fines, Fast;   // «задержания/штрафы» §8.2
    public float PaySum, BonusSum;
    public PoliceCall Current;        // один активный вызов (v1)
    public float ArrestT;             // прогресс задержания, с
    public float RespondT;            // время с принятия вызова, с («оперативно»)
    public bool ArrestStarted;        // задержание начато (фиксирует «оперативно»)
    public bool FastOk;               // выезд «оперативно» (≤ FastSec)
}

public static class PoliceShiftSim
{
    public const float ShiftBase = 60f;     // §8.2: база смены полицейского
    public const float PerArrest = 15f;     // оплата за задержание (v1)
    public const float BonusFrac = 0.25f;   // бонус «оперативно»
    public const float FastSec = 45f;       // задержание начато ≤ 45 с — «оперативно»
    public const float ArrestSec = 15f;     // длительность задержания (v1)
    public const float ArrestRange = 12f;   // задержание из ТС в 12 м (v1)

    public static PoliceCall MakeCall(int id, Vector3 pos, double hours,
        int incidentId = -1) => new()
    {
        Id = id,
        Pos = pos,
        IncidentId = incidentId,
    };

    /// <summary>Принять выезд (диспетчер 02): один активный вызов (v1),
    /// неактивная смена не берёт.</summary>
    public static bool Accept(PoliceShift sh, PoliceCall c)
    {
        if (sh == null || c == null || !sh.Active || sh.Current != null)
            return false;
        sh.Current = c;
        sh.Issued++;
        sh.ArrestT = 0f;
        sh.RespondT = 0f;
        sh.ArrestStarted = false;
        sh.FastOk = false;
        return true;
    }

    /// <summary>Шаг задержания за кадр: RespondT тикает всегда (время от
    /// принятия вызова — для «оперативно»); задержание идёт только в 12 м.
    /// true — задержание завершено (вызывайте Arrest).</summary>
    public static bool StepArrest(PoliceShift sh, float dt, float distM)
    {
        if (sh?.Current == null || dt <= 0f) return false;
        sh.RespondT += dt;
        if (distM > ArrestRange) return false;
        if (!sh.ArrestStarted)
        {
            sh.ArrestStarted = true;
            sh.FastOk = sh.RespondT <= FastSec;
        }
        sh.ArrestT += dt;
        return sh.ArrestT >= ArrestSec;
    }

    /// <summary>Задержан: оплата 15 ₡ + бонус «оперативно» 25 % (задержание
    /// начато ≤ 45 с с принятия вызова) + штраф выписан (Fines++). Возвращает
    /// (оплата, бонус, быстро); при пустой смене — нули.</summary>
    public static (float Pay, float Bonus, bool Fast) Arrest(PoliceShift sh)
    {
        if (sh?.Current == null) return (0f, 0f, false);
        bool fast = sh.FastOk;
        float bonus = fast ? PerArrest * BonusFrac : 0f;
        sh.PaySum += PerArrest;
        sh.BonusSum += bonus;
        sh.Arrests++;
        sh.Fines++;
        if (fast) sh.Fast++;
        sh.Current = null;
        sh.ArrestT = 0f;
        sh.RespondT = 0f;
        sh.ArrestStarted = false;
        sh.FastOk = false;
        return (PerArrest, bonus, fast);
    }

    /// <summary>«Не задержан»: NPC-патруль разнял драку первым
    /// (EmsSim resolved) — без оплаты, счётчик Missed. true — был
    /// активный вызов (повод для тоста).</summary>
    public static bool ForfeitNpc(PoliceShift sh)
    {
        if (sh?.Current == null) return false;
        sh.Current = null;
        sh.ArrestT = 0f;
        sh.RespondT = 0f;
        sh.ArrestStarted = false;
        sh.FastOk = false;
        sh.Missed++;
        return true;
    }

    /// <summary>Закрытие смены: база 60 ₡ (§8.2) — оплаты и бонусы уже
    /// начислены по ходу. Итог смены, Active=false; повтор — 0.</summary>
    public static float EndShift(PoliceShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
