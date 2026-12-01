using System;
using UnityEngine;

namespace SmartRadicalAI;

public static class RadicalBrain
{
    private const int MaxBounces = 32;
    private const float CostPerBounce = 0.02f;
    private const float KillableVolleyRatio = 0.35f;
    private static bool _loggedActive;

    public static Vector2 PickBestAimDir(Vector3 pos, Vector2 curAimDir, float curAimTheta)
    {
        try
        {
            if (!_loggedActive)
            {
                _loggedActive = true;
                Debug.Log("[SmartRadicalAI] Custom Aim AI (RadicalBrain) is ACTIVE!");
            }

            float volleyDmg = EstimateVolleyDamage();
            float pierceWeight = ComputePierceWeight();
            float curScore = EvaluateShot(pos, curAimDir, volleyDmg, pierceWeight);
            Vector2 bestDir = curAimDir;
            float bestScore = curScore;

            bool anyDir = CharBattleInst.I.GetAimMode() == AimMode.kAnyDir;
            float minTheta = anyDir ? 0f : BallMgr.I.GetMinTheta();
            float maxTheta = anyDir ? (float)(Math.PI * 2.0) : BallMgr.I.GetMaxTheta();

            // 1. Evaluate 96 finely spaced angles across the full legal arc
            const int steps = 96;
            for (int i = 0; i <= steps; i++)
            {
                float theta = Mathf.Lerp(minTheta, maxTheta, (float)i / steps);
                Vector2 dir = new Vector2(Mathf.Cos(theta), Mathf.Sin(theta));
                float s = EvaluateShot(pos, dir, volleyDmg, pierceWeight);
                if (s > bestScore)
                {
                    bestScore = s;
                    bestDir = dir;
                }
            }

            // 2. Directly probe high-value targets (bosses + boss flanks for ricochet, dynamite, killable threats, low-HP enemies)
            var pieces = BattleSaveData.I.Pieces;
            float attackY = GridMgr.I.AttackY;
            for (int i = 0; i < pieces.Count; i++)
            {
                GridPieceInst inst = pieces[i];
                if (inst == null || inst.Obj == null || !inst.CanBeDamaged())
                {
                    continue;
                }
                if (inst.Type.ShouldNotHit() || inst.Obj.ShouldAIIgnore())
                {
                    continue;
                }

                float distToAttackY = Mathf.Abs(inst.Obj.transform.position.y - attackY);
                bool isBoss = inst.Type.IsBoss();
                bool killable = !IsTankEnemy(inst, volleyDmg);
                bool highPriority = isBoss
                    || inst.Type.IsDynamite()
                    || (killable && distToAttackY < 7.5f)
                    || (inst.MaxHealth > 0 && (float)inst.CurHealth / inst.MaxHealth <= 0.45f)
                    || (killable && Vector2.Distance(inst.Obj.transform.position, pos) < 6.5f);

                if (!highPriority)
                {
                    continue;
                }

                Vector2 ePos = inst.Obj.transform.position;
                ProbeTargetPoint(pos, ePos, volleyDmg, pierceWeight, anyDir, minTheta, maxTheta, ref bestScore, ref bestDir);

                // For Bosses: also probe left/right flanks so non-piercing balls discover high-value
                // Boss-to-minion ricochet & wall-pinball angles instead of only shooting dead-center!
                if (isBoss)
                {
                    float halfW = 1.0f;
                    try
                    {
                        var info = inst.GetInfo();
                        if (info != null)
                        {
                            halfW = Mathf.Max(0.75f, info.GridWidth * 0.5f);
                        }
                    }
                    catch
                    {
                    }
                    ProbeTargetPoint(pos, new Vector2(ePos.x - halfW * 0.55f, ePos.y), volleyDmg, pierceWeight, anyDir, minTheta, maxTheta, ref bestScore, ref bestDir);
                    ProbeTargetPoint(pos, new Vector2(ePos.x + halfW * 0.55f, ePos.y), volleyDmg, pierceWeight, anyDir, minTheta, maxTheta, ref bestScore, ref bestDir);
                    ProbeTargetPoint(pos, new Vector2(ePos.x - halfW * 0.90f, ePos.y), volleyDmg, pierceWeight, anyDir, minTheta, maxTheta, ref bestScore, ref bestDir);
                    ProbeTargetPoint(pos, new Vector2(ePos.x + halfW * 0.90f, ePos.y), volleyDmg, pierceWeight, anyDir, minTheta, maxTheta, ref bestScore, ref bestDir);
                }
            }

            // 3. Hysteresis: keep current aim if the new angle is only marginally better
            //    so Player.RunAI() doesn't stall rotating back and forth between similar shots.
            if (curScore > 1f && bestScore < curScore * 1.08f + 3f)
            {
                return curAimDir;
            }

            return bestDir;
        }
        catch
        {
            return curAimDir;
        }
    }

    private static void ProbeTargetPoint(
        Vector3 shootPos,
        Vector2 targetPoint,
        float volleyDmg,
        float pierceWeight,
        bool anyDir,
        float minTheta,
        float maxTheta,
        ref float bestScore,
        ref Vector2 bestDir)
    {
        Vector2 dir = (targetPoint - (Vector2)shootPos).normalized;
        if (dir.sqrMagnitude < 0.001f)
        {
            return;
        }
        if (anyDir || IsAngleInRange(dir, minTheta, maxTheta))
        {
            float s = EvaluateShot(shootPos, dir, volleyDmg, pierceWeight);
            if (s > bestScore)
            {
                bestScore = s;
                bestDir = dir;
            }
        }
    }

    internal static float EvaluateBestPositionScore(Vector3 candPos, float volleyDmg)
    {
        bool anyDir = CharBattleInst.I.GetAimMode() == AimMode.kAnyDir;
        float minTheta = anyDir ? 0f : BallMgr.I.GetMinTheta();
        float maxTheta = anyDir ? (float)(Math.PI * 2.0) : BallMgr.I.GetMaxTheta();
        float pierceWeight = ComputePierceWeight();

        float best = float.NegativeInfinity;
        const int probeSteps = 14;
        for (int i = 0; i <= probeSteps; i++)
        {
            float theta = Mathf.Lerp(minTheta, maxTheta, (float)i / probeSteps);
            Vector2 dir = new Vector2(Mathf.Cos(theta), Mathf.Sin(theta));
            float s = EvaluateShot(candPos, dir, volleyDmg, pierceWeight);
            if (s > best)
            {
                best = s;
            }
        }
        return best;
    }

    /// <summary>
    /// Computes [0..1] fraction of the player's current build that pierces through enemies
    /// instead of bouncing off them (character props + passives + Ghost/Drill/Assassin balls).
    /// </summary>
    private static float ComputePierceWeight()
    {
        try
        {
            if (CharBattleInst.I != null
                && (CharBattleInst.I.HasProp(CharProp.kNoEnemyBounce)
                    || CharBattleInst.I.HasProp(CharProp.kPierceUntilWall)))
            {
                return 1f;
            }

            float weight = 0f;
            var passives = BattleSaveData.I?.Passives;
            if (passives != null)
            {
                for (int i = 0; i < passives.Count; i++)
                {
                    PassiveInst p = passives[i];
                    if (p == null) continue;
                    if (p.Type == PassiveType.kEtherealCloak || p.Type == PassiveType.kPhantomRegalia)
                    {
                        weight = Mathf.Max(weight, 0.85f);
                    }
                    else if (p.Type == PassiveType.kPiercingRounds || p.Type == PassiveType.kReachersDrill)
                    {
                        weight = Mathf.Max(weight, 0.45f);
                    }
                }
            }

            var heroes = BattleSaveData.I?.Heroes;
            if (heroes != null && heroes.Count > 0)
            {
                int pierceCount = 0;
                for (int i = 0; i < heroes.Count; i++)
                {
                    HeroInst h = heroes[i];
                    if (h == null) continue;
                    if (h.HasSpecial(BallSpecialType.kGhost)
                        || h.HasSpecial(BallSpecialType.kAssassin)
                        || h.HasSpecial(BallSpecialType.kDrill)
                        || h.HasSpecial(BallSpecialType.kReaper)
                        || h.HasSpecial(BallSpecialType.kBanshee))
                    {
                        pierceCount++;
                    }
                }
                float ballRatio = (float)pierceCount / heroes.Count;
                weight = Mathf.Max(weight, ballRatio);
            }

            return Mathf.Clamp01(weight);
        }
        catch
        {
            return 0f;
        }
    }

    /// <summary>
    /// Estimates total full-volley damage of the player's current build (all equipped hero balls
    /// + all follower/baby balls, whether ready or currently in flight) so the tank/killable
    /// decision stays stable mid-volley and doesn't underestimate damage when balls are out flying.
    /// </summary>
    internal static float EstimateVolleyDamage()
    {
        try
        {
            float totalDmg = 0f;

            var heroes = BattleSaveData.I.Heroes;
            if (heroes != null)
            {
                for (int i = 0; i < heroes.Count; i++)
                {
                    HeroInst h = heroes[i];
                    if (h == null)
                    {
                        continue;
                    }
                    int lvl = h.Lvl;
                    float avg = 0.5f * (h.GetMinDamage(lvl) + h.GetMaxDamage(lvl));
                    HeroInfo info = h.GetInfo();
                    // Account for multi-bounce hits + AOE/status procs per volley (single-hit estimate undercounts real DPS by ~4x!)
                    float bounceMult = (info != null && info.IsMerged()) ? 4.5f : 3.5f;
                    totalDmg += avg * bounceMult;
                }
            }

            int totalFollowers = 0;
            if (BallMgr.I != null)
            {
                totalFollowers = BallMgr.I.GetNumReadyFollowers() + BallMgr.I.GetNumActiveFollowers();
            }
            float avgFollowerDmg = 0.5f * (StatUtl.GetFollowerDamageMin() + StatUtl.GetFollowerDamageMax());
            totalDmg += totalFollowers * avgFollowerDmg * 2.0f;

            if (CharBattleInst.I != null)
            {
                if (CharBattleInst.I.HasProp(CharProp.kDoubleBalls))
                {
                    totalDmg *= 2f;
                }
                if (CharBattleInst.I.HasProp(CharProp.kNoBallDamage))
                {
                    totalDmg *= 0.35f;
                }
            }

            return Mathf.Max(1f, totalDmg);
        }
        catch
        {
            return 100f;
        }
    }

    /// <summary>
    /// True if a normal enemy is too tough/tanky for a full volley to deal >= 60% of its remaining HP
    /// (or is front-shielded), meaning we should decide EARLY to skip it and clear enemies behind it.
    /// Mini-bosses and Bosses are NEVER skipped so they get focused down before chasing the player.
    /// </summary>
    internal static bool IsTankEnemy(GridPieceInst inst, float volleyDmg)
    {
        if (inst == null || inst.Obj == null)
        {
            return false;
        }
        if (inst.Type.IsBoss())
        {
            return false;
        }
        if (inst.Obj.IsShielded(Vector2.down))
        {
            return true;
        }
        return volleyDmg < inst.CurHealth * KillableVolleyRatio;
    }

    private static bool IsAngleInRange(Vector2 dir, float minTheta, float maxTheta)
    {
        float theta = Mathf.Atan2(dir.y, dir.x);
        if (theta < 0f)
        {
            theta += (float)(Math.PI * 2.0);
        }
        return theta >= minTheta && theta <= maxTheta;
    }

    private static float EvaluateShot(Vector3 shootPos, Vector2 aimDir, float volleyDmg, float pierceWeight)
    {
        if (pierceWeight <= 0.10f)
        {
            return EvaluateTrajectory(shootPos, aimDir, volleyDmg, pierceEnemies: false);
        }
        if (pierceWeight >= 0.90f)
        {
            return EvaluateTrajectory(shootPos, aimDir, volleyDmg, pierceEnemies: true);
        }

        float bounceScore = EvaluateTrajectory(shootPos, aimDir, volleyDmg, pierceEnemies: false);
        float pierceScore = EvaluateTrajectory(shootPos, aimDir, volleyDmg, pierceEnemies: true);
        return (1f - pierceWeight) * bounceScore + pierceWeight * pierceScore;
    }

    private static float EvaluateTrajectory(Vector3 shootPos, Vector2 aimDir, float volleyDmg, bool pierceEnemies)
    {
        int curBounceNum = 0;
        int enemyHits = 0;
        bool hitBoss = false;
        float score = 0f;
        RaycastBounce(shootPos, aimDir, volleyDmg, pierceEnemies, ref curBounceNum, ref enemyHits, ref hitBoss, ref score);
        score -= curBounceNum * CostPerBounce;
        return score;
    }

    private static void RaycastBounce(
        Vector3 pos,
        Vector2 aimDir,
        float volleyDmg,
        bool pierceEnemies,
        ref int curBounceNum,
        ref int enemyHits,
        ref bool hitBoss,
        ref float score)
    {
        if (curBounceNum >= MaxBounces)
        {
            return;
        }

        int availRaycastHit = ColMgr.I.GetAvailRaycastHit();
        bool released = false;
        try
        {
            int num = 0;
            if (CharBattleInst.I.HasProp(CharProp.kBoomerang))
            {
                Vector2 delta = aimDir - (Vector2)pos;
                float mag = delta.magnitude;
                if (mag > 0f)
                {
                    num = Physics2D.RaycastNonAlloc(pos, delta / mag, ColMgr.I.RaycastAlloc[availRaycastHit], mag, ColMgr.kLayerMaskAITargeting);
                }
            }
            else
            {
                num = Physics2D.RaycastNonAlloc(pos, aimDir, ColMgr.I.RaycastAlloc[availRaycastHit], 99f, ColMgr.kLayerMaskAITargeting);
            }

            float decay = 1f / (1f + curBounceNum * 0.03f);
            float attackY = GridMgr.I.AttackY;
            float floorY = Player.I.GetMinY() - 1.5f;

            for (int i = 0; i < num; i++)
            {
                RaycastHit2D hit = ColMgr.I.RaycastAlloc[availRaycastHit][i];
                if (hit.transform.position.y < floorY)
                {
                    break;
                }

                if (hit.collider.gameObject.layer == ColMgr.I.GetGameLayer(GameLayerType.kPickup))
                {
                    if (PoolMgr.I.ArrowColDict.ContainsKey(hit.collider))
                    {
                        ArrowObj arrowObj = PoolMgr.I.ArrowColDict[hit.collider];
                        score += (arrowObj.Type == ArrowType.kHoming || arrowObj.Type == ArrowType.kHomingRock)
                            ? 90f * decay
                            : 12f * decay;
                    }
                    continue;
                }

                Vector2 reflected = Vector2.Reflect(aimDir, -hit.normal).normalized;
                bool hitSolidEnemy = false;

                if (hit.collider.gameObject.layer == ColMgr.I.GetGameLayer(GameLayerType.kPiece)
                    && GridMgr.I.PieceColDict.ContainsKey(hit.collider))
                {
                    GridPieceObj pieceObj = GridMgr.I.PieceColDict[hit.collider];
                    if (!pieceObj.IsShielded(hit.normal)
                        && pieceObj.Inst.CanBeDamaged()
                        && !pieceObj.ShouldAIIgnore())
                    {
                        if (pieceObj.Inst.Type.ShouldNotHit() && !pieceObj.Inst.Type.IsStoneAlly())
                        {
                            score -= 500f * decay + 1f;
                        }
                        else
                        {
                            enemyHits++;
                            score += 3.5f * decay;
                            if (enemyHits >= 3)
                            {
                                score += 2.0f * decay;
                            }

                            bool isBoss = pieceObj.Inst.Type.IsBoss();
                            if (isBoss)
                            {
                                // First Boss hit gives big anchor bonus; subsequent pinball re-hits on Boss also pay off strongly!
                                score += (hitBoss ? 55f : 110f) * decay;
                                hitBoss = true;
                            }
                            else
                            {
                                if (pieceObj.Inst.Type.IsDynamite())
                                {
                                    score += 25f * decay;
                                }
                                // Boss-to-minion ricochet / pierce-through bonus: prefer angles that hit Boss AND bounce/pierce into minions!
                                if (hitBoss)
                                {
                                    score += 18f * decay;
                                }
                            }

                            if (pieceObj.Type != GridPieceType.kDecoy)
                            {
                                float hpRatio = pieceObj.Inst.MaxHealth > 0
                                    ? (float)pieceObj.Inst.CurHealth / pieceObj.Inst.MaxHealth
                                    : 1f;

                                score += (1f - hpRatio) * 3.5f * decay;

                                float distToAttackY = Mathf.Abs(hit.transform.position.y - attackY);
                                bool tank = IsTankEnemy(pieceObj.Inst, volleyDmg);

                                if (distToAttackY < 4.5f)
                                {
                                    // TOP PRIORITY: NEVER let close enemies overrun into melee range!
                                    // Must decisively beat distant backline multi-bounces or far Boss shots.
                                    if (!tank)
                                    {
                                        score += (350f + (4.5f - distToAttackY) * 140f) * decay;
                                    }
                                    else if (!isBoss)
                                    {
                                        score += (220f + (4.5f - distToAttackY) * 90f) * decay;
                                    }
                                }
                                else if (distToAttackY < 8.5f)
                                {
                                    if (!tank)
                                    {
                                        score += (60f + (8.5f - distToAttackY) * 45f) * decay;
                                    }
                                    else if (!isBoss)
                                    {
                                        // Only skip high-HP front tanks while they are still well above AttackY
                                        if (enemyHits == 1 && !pierceEnemies)
                                        {
                                            score -= 10f * decay;
                                        }
                                    }
                                }
                                else
                                {
                                    // Reward breaking into upper/backline formation (especially killable mobs behind tanks)
                                    score += (tank ? 1.5f : 3.5f) * decay;
                                }
                            }
                        }

                        if (!pieceObj.Inst.Type.IsGhostly())
                        {
                            hitSolidEnemy = true;
                        }
                    }
                }

                // Piercing balls (Ghost / Ethereal Cloak / Embedded / PierceUntilWall) pass straight through
                // enemies to score the entire line behind them, only bouncing when hitting walls!
                if (hitSolidEnemy && pierceEnemies)
                {
                    continue;
                }

                curBounceNum++;
                if (hit.normal.y < 0f && CharBattleInst.I.HasProp(CharProp.kBackRecall))
                {
                    break;
                }

                if (!CharBattleInst.I.HasProp(CharProp.kBoomerang))
                {
                    ColMgr.I.ReleaseRaycastHit(availRaycastHit);
                    released = true;
                    RaycastBounce(hit.point, reflected, volleyDmg, pierceEnemies, ref curBounceNum, ref enemyHits, ref hitBoss, ref score);
                    break;
                }
            }
        }
        finally
        {
            if (!released)
            {
                ColMgr.I.ReleaseRaycastHit(availRaycastHit);
            }
        }
    }
}
