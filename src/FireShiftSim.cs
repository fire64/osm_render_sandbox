using Godot;

/// <summary>
/// Ф17.23 (v0.108, GDD §8.2/§6.6/§5.8): смена «пожарный» — «смена на
/// части: пожары города», оценка «потушено/ущерб», база 70 ₡ (§8.2).
/// Диспетчер 01 отдаёт активный пожар города (EmsSim Incident, Kind=Fire),
/// игрок в красном ТС (§5.8) подвозит ствол: струя достаёт на 25 м,
/// готовность через 40 с струи; гидрант ближе 60 м — ×1.5 (§6.6).
/// NPC-экипажи ведут ту же гонку (300 с на месте §6.6) — потушили первым
/// чужие → «ущерб» (Missed, без оплаты). Оплата 15 ₡ за пожар + бонус
/// «быстро» 25 % при чистой струе ≤ 30 с (с гидрантом 40/1.5 ≈ 26.7 с
/// достигается, без — нет; решение v1 — GDD цену пожара не задаёт).
/// Чистая логика (без сцены) — самотест зовёт напрямую; ввод/HUD/маркеры —
/// LivingCity.StepFireJob.
/// </summary>
public sealed class FireTask
{
    public int Id;
    public Vector3 Pos;               // мировая точка пожара (дорога)
    public float HydrantDist = 999f;  // §6.6: гидрант рядом — ×1.5
    public int IncidentId = -1;       // связь с EmsSim.Incident (-1 — демо)
}

public sealed class FireShift
{
    public bool Active;
    public double StartHours;
    public int Issued, Extinguished, Missed, Fast;   // «потушено/ущерб»
    public float PaySum, BonusSum;
    public FireTask Current;          // один активный пожар (v1)
    public float StreamT;             // прогресс тушения (с учётом ×1.5)
    public float JetWallT;            // чистая струя, с (для бонуса «быстро»)
}

public static class FireShiftSim
{
    public const float ShiftBase = 70f;     // §8.2: база смены пожарного
    public const float PerFire = 15f;       // оплата за пожар (решение v1)
    public const float BonusFrac = 0.25f;   // бонус «быстро»
    public const float FastSec = 30f;       // чистая струя ≤ 30 с — «быстро»
    public const float ExtinguishSec = 40f; // прогресс до готовности (v1)
    public const float HydrantMult = 1.5f;  // §6.6: гидрант < 60 м — ×1.5
    public const float HydrantNear = 60f;   // порог гидранта (§6.6)
    public const float JetRange = 25f;      // струя достаёт (решение v1)

    public static FireTask MakeTask(int id, Vector3 pos, double hours,
        float hydrantDist, int incidentId = -1) => new()
    {
        Id = id,
        Pos = pos,
        HydrantDist = hydrantDist,
        IncidentId = incidentId,
    };

    /// <summary>Принять выезд (диспетчер 01): один активный пожар (v1),
    /// неактивная смена не берёт.</summary>
    public static bool Accept(FireShift sh, FireTask t)
    {
        if (sh == null || t == null || !sh.Active || sh.Current != null)
            return false;
        sh.Current = t;
        sh.Issued++;
        sh.StreamT = 0f;
        sh.JetWallT = 0f;
        return true;
    }

    /// <summary>Шаг струи за кадр: вне 25 м — не тает; гидрант < 60 м —
    /// прогресс ×1.5 (§6.6); JetWallT — чистая струя (бонус «быстро»).
    /// true — пожар потушен (вызывайте Extinguish).</summary>
    public static bool StepJet(FireShift sh, float dt, float distM)
    {
        if (sh?.Current == null || dt <= 0f || distM > JetRange)
            return false;
        float rate = sh.Current.HydrantDist < HydrantNear ? HydrantMult : 1f;
        sh.StreamT += dt * rate;
        sh.JetWallT += dt;
        return sh.StreamT >= ExtinguishSec;
    }

    /// <summary>Потушен: оплата 15 ₡ + бонус «быстро» 25 % (чистая струя
    /// ≤ 30 с — достигается только с гидрантом ×1.5). Возвращает
    /// (оплата, бонус, быстро); при пустой смене — нули.</summary>
    public static (float Pay, float Bonus, bool Fast) Extinguish(FireShift sh)
    {
        if (sh?.Current == null) return (0f, 0f, false);
        bool fast = sh.JetWallT <= FastSec + 1e-3f;
        float bonus = fast ? PerFire * BonusFrac : 0f;
        sh.PaySum += PerFire;
        sh.BonusSum += bonus;
        sh.Extinguished++;
        if (fast) sh.Fast++;
        sh.Current = null;
        sh.StreamT = 0f;
        sh.JetWallT = 0f;
        return (PerFire, bonus, fast);
    }

    /// <summary>«Ущерб»: активный пожар потушил NPC-экипаж первым
    /// (EmsSim resolved) — без оплаты, счётчик Missed. true — был
    /// активный пожар (повод для тоста).</summary>
    public static bool ForfeitNpc(FireShift sh)
    {
        if (sh?.Current == null) return false;
        sh.Current = null;
        sh.StreamT = 0f;
        sh.JetWallT = 0f;
        sh.Missed++;
        return true;
    }

    /// <summary>Закрытие смены: база 70 ₡ (§8.2) — оплаты и бонусы уже
    /// начислены по ходу. Итог смены, Active=false; повтор — 0.</summary>
    public static float EndShift(FireShift sh)
    {
        if (sh == null || !sh.Active) return 0f;
        sh.Active = false;
        return ShiftBase;
    }
}
