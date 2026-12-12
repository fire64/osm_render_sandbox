using Godot;

/// <summary>
/// Ф17.24 (v0.109, GDD §8.2/§6.6/§5.8): смена «медик» — «выезды со
/// скорой», оценка «спасённые», база 65 ₡ (§8.2). Диспетчер 103 отдаёт
/// Medical-инцидент города (EmsSim), игрок в белом ТС с синей мигалкой
/// (§5.8) подъезжает: помощь из ТС в радиусе 10 м, 20 с; помощь начата
/// ≤ 60 с с принятия вызова — бонус «скоро» 25 % (решение v1 — GDD цену
/// выезда и порог «скоро» не задаёт). NPC-скорая ведёт ту же гонку
/// (на месте 180 с, §6.6) — увезла пациента первой → Lost, без оплаты.
/// Чистая логика (без сцены) — самотест зовёт напрямую; ввод/HUD/маркер —
/// LivingCity.StepMedJob.
/// </summary>
public sealed class MedCall
{
    public int Id;
    public Vector3 Pos;               // мировая точка пациента (дорога)
    public int IncidentId = -1;       // связь с EmsSim.Incident (-1 — демо)
}

public sealed class MedShift
{
    public bool Active;
    public double StartHours;
    public int Issued, Saved, Lost, Fast;   // «спасённые» §8.2
    public float PaySum, BonusSum;
    public MedCall Current;           // один активный вызов (v1)
    public float AidT;                // прогресс помощи, с
    public float RespondT;            // время с принятия вызова, с («скоро»)
    public bool AidStarted;           // помощь начата (фиксирует «скоро»)
    public bool FastOk;               // выезд «скоро» (≤ FastSec)
}

public static class MedShiftSim
{
    public const float ShiftBase = 65f;     // §8.2: база смены медика
    public const float PerSave = 15f;       // оплата за спасённого (v1)
    public const float BonusFrac = 0.25f;   // бонус «скоро»
    public const float FastSec = 60f;       // помощь начата ≤ 60 с — «скоро»
    public const float AidSec = 20f;        // длительность помощи (v1)
    public const float AidRange = 10f;      // помощь из ТС в 10 м (v1)

    public static MedCall MakeCall(int id, Vector3 pos, double hours,
        int incidentId = -1) => new()
    {
        Id = id,
        Pos = pos,
        IncidentId = incidentId,
    };

    /// <summary>Принять выезд (диспетчер 103): один активный вызов (v1),
    /// неактивная смена не берёт.</summary>
    public static bool Accept(MedShift sh, MedCall c)
    {
        if (sh == null || c == null || !sh.Active || sh.Current != null)
            return false;
        sh.Current = c;
        sh.Issued++;
        sh.AidT = 0f;
        sh.RespondT = 0f;
        sh.AidStarted = false;
        sh.FastOk = false;
        return true;
    }

    /// <summary>Шаг помощи за кадр: RespondT тикает всегда (время от
    /// принятия вызова — для «скоро»); помощь идёт только в 10 м.
    /// true — помощь завершена (вызывайте Stabilize).</summary>
    public static bool StepAid(MedShift sh, float dt, float distM)
    {
        if (sh?.Current == null || dt <= 0f) return false;
        sh.RespondT += dt;
        if (distM > AidRange) return false;
        if (!sh.AidStarted)
        {
            sh.AidStarted = true;
            sh.FastOk = sh.RespondT <= FastSec;
        }
        sh.AidT += dt;
        return sh.AidT >= AidSec;
    }

    /// <summary>Спасён: оплата 15 ₡ + бонус «скоро» 25 % (помощь начата
    /// ≤ 60 с с принятия вызова). Возвращает (оплата, бонус, быстро);
    /// при пустой смене — нули.</summary>
    public static (float Pay, float Bonus, bool Fast) Stabilize(MedShift sh)
    {
        if (sh?.Current == null) return (0f, 0f, false);
        bool fast = sh.FastOk;
        float bonus = fast ? PerSave * BonusFrac : 0f;
        sh.PaySum += PerSave;
        sh.BonusSum += bonus;
        sh.Saved++;
        if (fast) sh.Fast++;
        sh.Current = null;
        sh.AidT = 0f;
        sh.RespondT = 0f;
        sh.AidStarted = false;
        sh.FastOk = false;
        return (PerSave, bonus, fast);
    }

    /// <summary>«Не спасён»: NPC-скорая увезла пациента первой
    /// (EmsSim resolved) — без оплаты, счётчик Lost. true — был
    /// активный вызов (повод для тоста).</summary>
    public static bool ForfeitNpc(MedShift sh)
    {
        if (sh?.Current == null) return false;
        sh.Current = null;
        sh.AidT = 0f;
        sh.RespondT = 0f;
        sh.AidStarted = false;
        sh.FastOk = false;
        sh.Lost++;
        return true;
    }

    /// <summary>Закрытие смены: база 65 ₡ (§8.2) — оплаты и бонусы уже
    /// начислены по ходу. Итог смены, Active=false; повтор — 0.</summary>
    public static float EndShift(MedShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
