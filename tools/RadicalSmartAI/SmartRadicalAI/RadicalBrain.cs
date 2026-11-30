using System;
using UnityEngine;

namespace SmartRadicalAI;

public static class RadicalBrain
{
    private const int MaxBounces = 32;
    private const float CostPerBounce = 0.02f;
    private const float KillableVolleyRatio = 0.60f;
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
            float curScore = EvaluateShot(pos, curAimDir, volleyDmg);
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
                float s = EvaluateShot(pos, dir, volleyDmg);
                if (s > bestScore)
                {
                    bestScore = s;
                    bestDir = dir;
                }
            }

            // 2. Directly probe high-value targets (bosses, dynamite, killable threats, low-HP enemies)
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
                bool killable = !IsTankEnemy(inst, volleyDmg);
                bool highPriority = inst.Type.IsBoss()
                    || inst.Type.IsDynamite()
                    || (killable && distToAttackY < 7.5f)
                    || (inst.MaxHealth > 0 && (float)inst.CurHealth / inst.MaxHealth <= 0.45f)
                    || (killable && Vector2.Distance(inst.Obj.transform.position, pos) < 6.5f);

                if (!highPriority)
                {
                    continue;
                }

                Vector2 dir = ((Vector2)(inst.Obj.transform.position - pos)).normalized;
                if (dir.sqrMagnitude < 0.001f)
                {
                    continue;
                }

                if (anyDir || IsAngleInRange(dir, minTheta, maxTheta))
                {
                    float s = EvaluateShot(pos, dir, volleyDmg);
                    if (s > bestScore)
                    {
                        bestScore = s;
                        bestDir = dir;
                    }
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

    internal static float EvaluateBestPositionScore(Vector3 candPos, float volleyDmg)
    {
        bool anyDir = CharBattleInst.I.GetAimMode() == AimMode.kAnyDir;
        float minTheta = anyDir ? 0f : BallMgr.I.GetMinTheta();
        float maxTheta = anyDir ? (float)(Math.PI * 2.0) : BallMgr.I.GetMaxTheta();

        float best = float.NegativeInfinity;
        const int probeSteps = 14;
        for (int i = 0; i <= probeSteps; i++)
        {
            float theta = Mathf.Lerp(minTheta, maxTheta, (float)i / probeSteps);
            Vector2 dir = new Vector2(Mathf.Cos(theta), Mathf.Sin(theta));
            float s = EvaluateShot(candPos, dir, volleyDmg);
            if (s > best)
            {
                best = s;
            }
        }
        return best;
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
                    if (info != null && info.IsMerged())
                    {
                        avg *= 1.4f;
                    }
                    totalDmg += avg;
                }
            }

            int totalFollowers = 0;
            if (BallMgr.I != null)
            {
                totalFollowers = BallMgr.I.GetNumReadyFollowers() + BallMgr.I.GetNumActiveFollowers();
            }
            float avgFollowerDmg = 0.5f * (StatUtl.GetFollowerDamageMin() + StatUtl.GetFollowerDamageMax());
            totalDmg += totalFollowers * avgFollowerDmg;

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

    private static float EvaluateShot(Vector3 shootPos, Vector2 aimDir, float volleyDmg)
    {
        int curBounceNum = 0;
        int enemyHits = 0;
        float score = 0f;
        RaycastBounce(shootPos, aimDir, volleyDmg, ref curBounceNum, ref enemyHits, ref score);
        score -= curBounceNum * CostPerBounce;
        return score;
    }

    private static void RaycastBounce(
        Vector3 pos,
        Vector2 aimDir,
        float volleyDmg,
        ref int curBounceNum,
        ref int enemyHits,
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

                            if (pieceObj.Inst.Type.IsBoss())
                            {
                                score += 110f * decay;
                            }
                            else if (pieceObj.Inst.Type.IsDynamite())
                            {
                                score += 25f * decay;
                            }

                            if (pieceObj.Type != GridPieceType.kDecoy)
                            {
                                float hpRatio = pieceObj.Inst.MaxHealth > 0
                                    ? (float)pieceObj.Inst.CurHealth / pieceObj.Inst.MaxHealth
                                    : 1f;

                                score += (1f - hpRatio) * 3.5f * decay;

                                float distToAttackY = Mathf.Abs(hit.transform.position.y - attackY);
                                bool tank = IsTankEnemy(pieceObj.Inst, volleyDmg);

                                if (distToAttackY < 7.5f)
                                {
                                    if (!tank)
                                    {
                                        // Killable threat (>= 60% HP per volley): commit decisively!
                                        if (distToAttackY < 3.5f)
                                        {
                                            score += (110f + (3.5f - distToAttackY) * 60f) * decay;
                                        }
                                        else
                                        {
                                            score += (7.5f - distToAttackY) * 20f * decay;
                                        }
                                    }
                                    else if (!pieceObj.Inst.Type.IsBoss())
                                    {
                                        // Early-skip decision for front tanks: don't waste the opening shot
                                        // bouncing off a tank that blocks the killable enemies behind it.
                                        if (enemyHits == 1)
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

                curBounceNum++;
                if ((hitSolidEnemy && CharBattleInst.I.HasProp(CharProp.kNoEnemyBounce))
                    || (hit.normal.y < 0f && CharBattleInst.I.HasProp(CharProp.kBackRecall)))
                {
                    break;
                }

                if (!CharBattleInst.I.HasProp(CharProp.kBoomerang))
                {
                    ColMgr.I.ReleaseRaycastHit(availRaycastHit);
                    released = true;
                    RaycastBounce(hit.point, reflected, volleyDmg, ref curBounceNum, ref enemyHits, ref score);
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
