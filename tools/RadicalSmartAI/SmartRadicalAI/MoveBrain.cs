using System;
using System.Collections.Generic;
using UnityEngine;

namespace SmartRadicalAI;

public static class MoveBrain
{
    // Space-time pocket dodge tuning
    private const float ArrowLookaheadHorizon = 2.8f;
    private const float BasePlayerRadius = 0.45f;
    private const float ArrowSafetyMargin = 0.42f;
    private const float ArrowComfortExtra = 0.65f;
    private const float CannonballSafetyMargin = 0.42f;
    private const float LaserSafetyMargin = 0.42f;
    private const float TacticalReevalInterval = 0.20f;

    // Extra safety padding on top of GridPieceObj.IsPlayerInRange()'s exact punch radius (GridHeight * 0.5f + 1.5f)
    private const float EnemyPunchExtraCircle = 0.75f;
    private const float EnemyPunchExtraOverhead = 1.35f;
    private const float BossExtraPunchBuffer = 0.55f;

    private const int NumAngles = 16;
    private const int MaxArrows = 128;
    private const int MaxCannonballs = 64;
    private const int MaxLasers = 32;
    private const int MaxCandidates = 112;

    private struct ArrowThreat
    {
        public Vector2 Pos;
        public Vector2 Vel;
        public float Speed;
        public float Radius;
        public bool IsHoming;
        public bool BouncesY;
    }

    private struct CannonballHazard
    {
        public Vector2 Center;
        public float Radius;
        public float ImpactElapsed;
        public float ExpireElapsed;
    }

    private struct LaserHazard
    {
        public Transform StartXfm;
        public Vector2 FallbackStart;
        public Vector2 Dir;
        public float HalfWidth;
        public float FireElapsed;
        public float ExpireElapsed;
    }

    private static readonly Vector2[] RingDirs = BuildRingDirs();
    private static readonly float[] RingRadii = { 0.75f, 1.45f, 2.35f, 3.45f, 4.65f };

    // Pre-allocated buffers (zero per-frame GC)
    private static readonly ArrowThreat[] Arrows = new ArrowThreat[MaxArrows];
    private static int _arrowCount;

    private static readonly Vector2[] Candidates = new Vector2[MaxCandidates];
    private static int _candidateCount;

    private static readonly List<CannonballHazard> ActiveCannonballs = new List<CannonballHazard>(MaxCannonballs);
    private static readonly List<LaserHazard> ActiveLasers = new List<LaserHazard>(MaxLasers);

    private static bool _loggedActive;
    private static bool _loggedError;
    private static Vector2 _tacticalGoal;
    private static bool _hasTacticalGoal;
    private static float _lastTacticalEvalTime = -999f;
    private static float _lastBattleElapsed = -1f;
    private static Vector2 _lastChosenTarget;
    private static bool _hasLastChosenTarget;
    private static float _lastHitLogTime = -999f;

    private static Vector2[] BuildRingDirs()
    {
        var dirs = new Vector2[NumAngles];
        float step = ((float)Math.PI * 2f) / NumAngles;
        for (int i = 0; i < NumAngles; i++)
        {
            float a = i * step;
            dirs[i] = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
        }
        return dirs;
    }

    /// <summary>
    /// Hooked at the start of CannonballObj.Run(CannonballType, Vector3 srcPos, Vector3 tgtPos, float previewLen, float radius, int dmg).
    /// Exact timeline from CannonballObj._RunCannonball: 0.75s rise + max(0.5f, previewLen) wait &amp; drop.
    /// </summary>
    public static void RegisterCannonball(Vector3 tgtPos, float previewLen, float radius)
    {
        try
        {
            if (BattleSaveData.I == null)
            {
                return;
            }
            float elapsed = BattleSaveData.I.ElapsedTime;
            float delay = 0.75f + Mathf.Max(0.5f, previewLen);
            if (CharBattleInst.I != null && CharBattleInst.I.GetTimeMode() == TimeMode.kTurnBased && LevelMgr.I != null)
            {
                delay += LevelMgr.I.GetTurnLen();
            }

            if (ActiveCannonballs.Count >= MaxCannonballs)
            {
                ActiveCannonballs.RemoveAt(0);
            }

            ActiveCannonballs.Add(new CannonballHazard
            {
                Center = new Vector2(tgtPos.x, tgtPos.y),
                Radius = Mathf.Max(0.35f, radius),
                ImpactElapsed = elapsed + delay,
                ExpireElapsed = elapsed + delay + 0.25f
            });
        }
        catch (Exception ex)
        {
            LogErrorOnce("RegisterCannonball", ex);
        }
    }

    /// <summary>
    /// Hooked at the start of EnemyLaserObj.Init(...).
    /// </summary>
    public static void RegisterLaser(Transform startXfm, Vector3 aimDir, float previewLen, float width)
    {
        try
        {
            if (BattleSaveData.I == null)
            {
                return;
            }
            float elapsed = BattleSaveData.I.ElapsedTime;
            Vector2 dir = new Vector2(aimDir.x, aimDir.y);
            if (dir.sqrMagnitude < 1e-4f)
            {
                dir = Vector2.down;
            }
            else
            {
                dir.Normalize();
            }

            if (ActiveLasers.Count >= MaxLasers)
            {
                ActiveLasers.RemoveAt(0);
            }

            ActiveLasers.Add(new LaserHazard
            {
                StartXfm = startXfm,
                FallbackStart = startXfm != null ? (Vector2)startXfm.position : Vector2.zero,
                Dir = dir,
                HalfWidth = Mathf.Max(0.25f, width * 0.5f),
                FireElapsed = elapsed + Mathf.Max(0.05f, previewLen),
                ExpireElapsed = elapsed + Mathf.Max(0.05f, previewLen) + 0.30f
            });
        }
        catch (Exception ex)
        {
            LogErrorOnce("RegisterLaser", ex);
        }
    }

    /// <summary>
    /// Lightweight hit telemetry hooked at the start of Player.Damage(float amt, PieceDmgType dmgType).
    /// Logs compact diagnostics whenever the AI takes damage so any remaining edge case is immediately visible in Player.log.
    /// </summary>
    public static void OnPlayerDamaged(Player player, float amt, PieceDmgType dmgType)
    {
        try
        {
            if (!_loggedActive || player == null || BattleSaveData.I == null)
            {
                return;
            }
            float now = Time.time;
            if (now - _lastHitLogTime < 0.35f)
            {
                return;
            }
            _lastHitLogTime = now;

            Vector2 curPos = player.transform.position;
            float baseSpd = UpgradeMgr.I != null ? UpgradeMgr.I.MoveSpeed : -1f;
            float shootSpd = UpgradeMgr.I != null ? UpgradeMgr.I.MoveSpeedWhileShooting : -1f;
            int ballState = BallMgr.I != null ? (int)BallMgr.I.GetBallState() : -1;

            float nearArrowDist = 999f;
            float nearArrowSpd = 0f;
            for (int i = 0; i < _arrowCount; i++)
            {
                float d = Vector2.Distance(curPos, Arrows[i].Pos);
                if (d < nearArrowDist)
                {
                    nearArrowDist = d;
                    nearArrowSpd = Arrows[i].Speed;
                }
            }

            float nearEnemyDist = 999f;
            float nearEnemyPunchR = 0f;
            var pieces = BattleSaveData.I.Pieces;
            if (pieces != null)
            {
                for (int i = 0; i < pieces.Count; i++)
                {
                    var inst = pieces[i];
                    if (IsHarmlessPiece(inst)) continue;
                    float d = Vector2.Distance(curPos, inst.Obj.transform.position);
                    if (d < nearEnemyDist)
                    {
                        nearEnemyDist = d;
                        nearEnemyPunchR = GetEnemyPunchRadius(inst);
                    }
                }
            }

            Debug.Log(
                $"[SmartRadicalAI] HIT type={dmgType} amt={amt:F0} pos=({curPos.x:F2},{curPos.y:F2}) " +
                $"tgt=({_lastChosenTarget.x:F2},{_lastChosenTarget.y:F2}) spd={baseSpd:F1}/{shootSpd:F1} ballState={ballState} " +
                $"arrows={_arrowCount}(near={nearArrowDist:F2},v={nearArrowSpd:F1}) " +
                $"nearEnemy={nearEnemyDist:F2}(punchR={nearEnemyPunchR:F2}) cbs={ActiveCannonballs.Count} lasers={ActiveLasers.Count}");
        }
        catch
        {
        }
    }

    /// <summary>
    /// Hooked in Player.RunMoveAI at IL_06b3 (after both pickup and combat branches converge).
    /// </summary>
    public static void AdjustTargetPos(Player player, ref Vector2 aiTgtPos)
    {
        try
        {
            if (player == null || BattleSaveData.I == null)
            {
                return;
            }

            if (CharBattleInst.I.HasProp(CharProp.kBrickBreaker)
                || CharBattleInst.I.GetTimeMode() == TimeMode.kTurnBased)
            {
                return;
            }

            if (!_loggedActive)
            {
                _loggedActive = true;
                Debug.Log("[SmartRadicalAI] Custom Move AI (Space-Time Pocket Dodge v4) is ACTIVE!");
            }

            float battleElapsed = BattleSaveData.I.ElapsedTime;
            if (battleElapsed < _lastBattleElapsed - 0.5f)
            {
                ActiveCannonballs.Clear();
                ActiveLasers.Clear();
                _hasTacticalGoal = false;
                _hasLastChosenTarget = false;
            }
            _lastBattleElapsed = battleElapsed;

            PruneExpiredHazards(battleElapsed);
            CollectActiveArrows();

            Vector2 curPos = player.transform.position;
            float minX = player.GetMinX();
            float maxX = player.GetMaxX();
            float minY = player.GetMinY();
            float maxY = player.GetMaxY();
            float attackY = GridMgr.I.AttackY;
            float now = TimeMgr.I != null ? TimeMgr.I.GetTime() : Time.time;

            GetPlayerMoveSpeeds(out float fastSpeed, out float reliableSpeed);
            float playerRadius = GetPlayerHitRadius(player);

            // 1. Determine macro tactical goal (killable/boss intercept, tank flank, or safe pickup)
            Vector2 origTgtPos = aiTgtPos;
            Vector2 goalPos = ResolveTacticalGoal(curPos, origTgtPos, attackY, now, minX, maxX, minY, maxY);

            // 2. Build candidate pockets (stay, goal, last chosen, cannonball exits, perpendicular arrow dodges, 5 radial rings)
            BuildCandidatePockets(curPos, goalPos, playerRadius, battleElapsed, minX, maxX, minY, maxY);

            // 3. Pick best pocket using dual-speed piecewise Move-then-Hold evaluation
            Vector2 bestTarget = ChooseBestPocket(
                curPos,
                goalPos,
                fastSpeed,
                reliableSpeed,
                playerRadius,
                battleElapsed,
                minX,
                maxX,
                minY,
                maxY);

            _lastChosenTarget = bestTarget;
            _hasLastChosenTarget = true;
            aiTgtPos = bestTarget;
        }
        catch (Exception ex)
        {
            LogErrorOnce("AdjustTargetPos", ex);
        }
    }

    private static void LogErrorOnce(string where, Exception ex)
    {
        if (!_loggedError)
        {
            _loggedError = true;
            Debug.LogWarning($"[SmartRadicalAI] MoveBrain.{where} exception: {ex}");
        }
    }

    private static void GetPlayerMoveSpeeds(out float fastSpeed, out float reliableSpeed)
    {
        float baseSpeed = UpgradeMgr.I != null ? UpgradeMgr.I.MoveSpeed : 5f;
        fastSpeed = Mathf.Max(1.0f, baseSpeed);
        reliableSpeed = fastSpeed;

        if (!CharBattleInst.I.HasProp(CharProp.kAlwaysShoot)
            && !CharBattleInst.I.HasProp(CharProp.kBrickBreaker)
            && UpgradeMgr.I != null
            && UpgradeMgr.I.MoveSpeedWhileShooting > 0f)
        {
            reliableSpeed = Mathf.Max(0.8f, Mathf.Min(fastSpeed, UpgradeMgr.I.MoveSpeedWhileShooting));
        }
    }

    private static float GetPlayerHitRadius(Player player)
    {
        float r = BasePlayerRadius;
        if (player.CharControllers != null && player.CharControllers.Length > 0)
        {
            Vector2 root = player.transform.position;
            float maxDist = 0f;
            for (int i = 0; i < player.CharControllers.Length; i++)
            {
                var cc = player.CharControllers[i];
                if (cc == null)
                {
                    continue;
                }
                if (cc.XfmColBot != null)
                {
                    float d = Vector2.Distance(root, cc.XfmColBot.position);
                    if (d > maxDist) maxDist = d;
                }
                if (cc.XfmColTop != null)
                {
                    float d = Vector2.Distance(root, cc.XfmColTop.position);
                    if (d > maxDist) maxDist = d;
                }
                float localMag = ((Vector2)cc.transform.localPosition).magnitude;
                if (localMag > maxDist) maxDist = localMag;
            }
            // Add capsule radius (0.0625) + trailing lag buffer for dual characters
            float multiExtra = player.CharControllers.Length > 1 ? 0.25f : 0f;
            r = Mathf.Max(r, Mathf.Min(1.25f, maxDist + 0.25f + multiExtra));
        }
        return r;
    }

    private static bool IsHarmlessPiece(GridPieceInst inst)
    {
        if (inst == null || inst.Obj == null)
        {
            return true;
        }
        if (inst.Obj.IsAlly())
        {
            return true;
        }
        return inst.Obj is GridPieceObjGemspring
            || inst.Obj is GridPieceObjGold
            || inst.Obj is GridPieceObjIVBag
            || inst.Obj is GridPieceObjDecoy
            || inst.Obj is GridPieceObjDynamite;
    }

    private static float GetEnemyPunchRadius(GridPieceInst inst)
    {
        // Exact formula from GridPieceObj.IsPlayerInRange(): GridHeight * 0.5f + 1.5f
        float gridH = 1f;
        try
        {
            var info = inst.GetInfo();
            if (info != null)
            {
                gridH = Mathf.Max(1f, info.GridHeight);
            }
        }
        catch
        {
        }
        return gridH * 0.5f + 1.5f;
    }

    private static void PruneExpiredHazards(float battleElapsed)
    {
        for (int i = ActiveCannonballs.Count - 1; i >= 0; i--)
        {
            if (battleElapsed > ActiveCannonballs[i].ExpireElapsed)
            {
                ActiveCannonballs.RemoveAt(i);
            }
        }

        for (int i = ActiveLasers.Count - 1; i >= 0; i--)
        {
            var l = ActiveLasers[i];
            if (battleElapsed > l.ExpireElapsed
                || (l.StartXfm != null && !l.StartXfm.gameObject.activeInHierarchy))
            {
                ActiveLasers.RemoveAt(i);
            }
        }
    }

    private static void CollectActiveArrows()
    {
        _arrowCount = 0;
        if (PoolMgr.I == null || PoolMgr.I.ArrowPool == null)
        {
            return;
        }

        float mult = UpgradeMgr.I != null ? UpgradeMgr.I.ProjSpeedMult : 1f;
        if (CharBattleInst.I != null && CharBattleInst.I.GetTimeMode() == TimeMode.kTurnBased)
        {
            mult *= 0.5f;
        }
        float speedScale = mult * 2f;

        var pools = PoolMgr.I.ArrowPool;
        for (int p = 0; p < pools.Length; p++)
        {
            var pool = pools[p];
            if (pool == null)
            {
                continue;
            }
            int count = pool.Count;
            for (int i = 0; i < count; i++)
            {
                if (_arrowCount >= MaxArrows)
                {
                    return;
                }
                ArrowObj arrow = pool[i];
                if (arrow == null || !arrow.gameObject.activeInHierarchy || arrow.IsFriendly())
                {
                    continue;
                }

                Vector2 pos = arrow.transform.position;
                Vector2 vel = new Vector2(arrow.AimDir.x, arrow.AimDir.y) * speedScale;

                // Player.FixedUpdate() uses 3D Physics.OverlapCapsuleNonAlloc against ArrowObj.DmgCol!
                float radius = 0.32f;
                if (arrow.DmgCol != null && arrow.DmgCol.enabled)
                {
                    Transform dmgXfm = arrow.DmgCol.transform;
                    pos = new Vector2(dmgXfm.position.x, dmgXfm.position.y);
                    Vector3 sc = dmgXfm.lossyScale;
                    radius = Mathf.Max(radius, Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.y)) * 0.5f);
                }
                if (arrow.Col != null && arrow.Col.enabled)
                {
                    Vector3 ext2 = arrow.Col.bounds.extents;
                    radius = Mathf.Max(radius, Mathf.Max(ext2.x, ext2.y));
                }
                radius = Mathf.Clamp(radius, 0.28f, 3.0f);

                Arrows[_arrowCount++] = new ArrowThreat
                {
                    Pos = pos,
                    Vel = vel,
                    Speed = vel.magnitude,
                    Radius = radius,
                    IsHoming = arrow.Type == ArrowType.kHoming || arrow.Type == ArrowType.kHomingRock,
                    BouncesY = arrow.Type == ArrowType.kEvilBall || arrow.Type == ArrowType.kBigEvilBall
                };
            }
        }
    }

    private static void AddCandidate(Vector2 p, float minX, float maxX, float minY, float maxY)
    {
        if (_candidateCount >= MaxCandidates)
        {
            return;
        }
        Candidates[_candidateCount++] = ClampToArena(p, minX, maxX, minY, maxY);
    }

    private static void BuildCandidatePockets(
        Vector2 curPos,
        Vector2 goalPos,
        float playerRadius,
        float battleElapsed,
        float minX,
        float maxX,
        float minY,
        float maxY)
    {
        _candidateCount = 0;

        // 0: Stay at current position
        AddCandidate(curPos, minX, maxX, minY, maxY);

        // 1: Macro tactical goal
        AddCandidate(goalPos, minX, maxX, minY, maxY);

        // 2: Previous chosen pocket (commitment)
        if (_hasLastChosenTarget)
        {
            AddCandidate(_lastChosenTarget, minX, maxX, minY, maxY);
        }

        // 3: Exact perpendicular sidestep pockets for the 2 closest approaching arrows
        int nearA1 = -1;
        int nearA2 = -1;
        float dSq1 = 64f;
        float dSq2 = 64f;
        for (int i = 0; i < _arrowCount; i++)
        {
            Vector2 dp = Arrows[i].Pos - curPos;
            if (Vector2.Dot(dp, Arrows[i].Vel) > 0.2f)
            {
                continue; // moving away
            }
            float d2 = dp.sqrMagnitude;
            if (d2 < dSq1)
            {
                dSq2 = dSq1;
                nearA2 = nearA1;
                dSq1 = d2;
                nearA1 = i;
            }
            else if (d2 < dSq2)
            {
                dSq2 = d2;
                nearA2 = i;
            }
        }
        AddPerpArrowSidesteps(nearA1, curPos, playerRadius, minX, maxX, minY, maxY);
        AddPerpArrowSidesteps(nearA2, curPos, playerRadius, minX, maxX, minY, maxY);

        // 4: Shortest radial exits for any Cannonball we are currently inside or near
        for (int i = 0; i < ActiveCannonballs.Count; i++)
        {
            CannonballHazard cb = ActiveCannonballs[i];
            float tRem = cb.ImpactElapsed - battleElapsed;
            if (tRem < -0.1f || tRem > 4.5f)
            {
                continue;
            }
            float safeR = cb.Radius + playerRadius + CannonballSafetyMargin + 0.40f;
            Vector2 fromCenter = curPos - cb.Center;
            float dist = fromCenter.magnitude;
            if (dist < safeR + 0.5f)
            {
                Vector2 outDir = dist > 0.05f ? fromCenter / dist : Vector2.right;
                AddCandidate(cb.Center + outDir * safeR, minX, maxX, minY, maxY);
                Vector2 perp = new Vector2(-outDir.y, outDir.x);
                AddCandidate(cb.Center + (outDir * 0.7f + perp * 0.7f).normalized * safeR, minX, maxX, minY, maxY);
                AddCandidate(cb.Center + (outDir * 0.7f - perp * 0.7f).normalized * safeR, minX, maxX, minY, maxY);
            }
        }

        // 5: 5 radial rings around curPos (16 angles x 5 radii = 80 pockets)
        for (int r = 0; r < RingRadii.Length; r++)
        {
            float rad = RingRadii[r];
            for (int a = 0; a < NumAngles; a++)
            {
                AddCandidate(curPos + RingDirs[a] * rad, minX, maxX, minY, maxY);
            }
        }
    }

    private static void AddPerpArrowSidesteps(
        int arrowIdx,
        Vector2 curPos,
        float playerRadius,
        float minX,
        float maxX,
        float minY,
        float maxY)
    {
        if (arrowIdx < 0 || arrowIdx >= _arrowCount)
        {
            return;
        }
        ArrowThreat a = Arrows[arrowIdx];
        if (a.Speed < 0.05f)
        {
            return;
        }
        Vector2 dir = a.Vel / a.Speed;
        Vector2 perp = new Vector2(-dir.y, dir.x);
        float step = a.Radius + playerRadius + ArrowSafetyMargin + 0.55f;
        AddCandidate(curPos + perp * step, minX, maxX, minY, maxY);
        AddCandidate(curPos - perp * step, minX, maxX, minY, maxY);
        // Also diagonal-behind (loop around the tail of slow arrows!)
        AddCandidate(curPos + (perp * 0.8f - dir * 0.6f) * step, minX, maxX, minY, maxY);
        AddCandidate(curPos + (-perp * 0.8f - dir * 0.6f) * step, minX, maxX, minY, maxY);
    }

    private static Vector2 ChooseBestPocket(
        Vector2 curPos,
        Vector2 goalPos,
        float fastSpeed,
        float reliableSpeed,
        float playerRadius,
        float battleElapsed,
        float minX,
        float maxX,
        float minY,
        float maxY)
    {
        float camMinY = CamMgr.I != null ? CamMgr.I.GetMinY() : minY - 1f;
        float camMaxY = CamMgr.I != null ? CamMgr.I.GetMaxY() : maxY + 8f;

        Vector2 bestTarget = curPos;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < _candidateCount; i++)
        {
            Vector2 cand = Candidates[i];
            Vector2 delta = cand - curPos;
            float moveDist = delta.magnitude;
            float tArriveFast = moveDist / fastSpeed;
            float tArriveSlow = moveDist / reliableSpeed;
            Vector2 moveDir = moveDist > 0.02f ? delta / moveDist : Vector2.zero;

            float hazard = EvaluatePocketHazard(
                curPos,
                cand,
                moveDir,
                tArriveFast,
                tArriveSlow,
                fastSpeed,
                reliableSpeed,
                playerRadius,
                battleElapsed,
                camMinY,
                camMaxY);

            // Goal proximity reward (guides macro positioning when safe, dwarfed by any real hazard)
            float distGoal = Vector2.Distance(cand, goalPos);
            float goalReward = -distGoal * 5.5f;

            // Minimal sidestep preference
            float travelCost = moveDist * 1.5f;

            // Gentle commitment bonus to prevent left-right oscillation
            float commitBonus = 0f;
            if (_hasLastChosenTarget)
            {
                float dPrev = Vector2.Distance(cand, _lastChosenTarget);
                if (dPrev < 0.65f)
                {
                    commitBonus = 8f * (1f - dPrev / 0.65f);
                }
            }

            // Mild anti-corner penalty
            float wallPenalty = 0f;
            float minWallX = Mathf.Min(cand.x - minX, maxX - cand.x);
            if (minWallX < 0.85f)
            {
                wallPenalty = (0.85f - minWallX) * 14f;
            }

            float score = -hazard + goalReward - travelCost + commitBonus - wallPenalty;
            if (score > bestScore)
            {
                bestScore = score;
                bestTarget = cand;
            }
        }

        return bestTarget;
    }

    /// <summary>
    /// Dual-speed piecewise trajectory hazard evaluation:
    /// - Segment 1 (moving): checked at BOTH fastSpeed and reliableSpeed (shooting speed) so mid-dodge firing never breaks the dodge.
    /// - Segment 2 (holding at candPos): checked from tArriveFast to horizon so arriving early never walks into a passing bullet.
    /// </summary>
    private static float EvaluatePocketHazard(
        Vector2 curPos,
        Vector2 candPos,
        Vector2 moveDir,
        float tArriveFast,
        float tArriveSlow,
        float fastSpeed,
        float reliableSpeed,
        float playerRadius,
        float battleElapsed,
        float camMinY,
        float camMaxY)
    {
        float totalPenalty = 0f;
        float seg1EndSlow = Mathf.Min(tArriveSlow, ArrowLookaheadHorizon);
        float seg1EndFast = Mathf.Min(tArriveFast, ArrowLookaheadHorizon);
        Vector2 velSlow = moveDir * reliableSpeed;
        Vector2 velFast = moveDir * fastSpeed;
        bool hasDualSpeed = fastSpeed > reliableSpeed + 0.25f;

        // 1. Flying Arrows — exact CPA on moving segment (both speeds) + holding segment
        for (int i = 0; i < _arrowCount; i++)
        {
            ArrowThreat a = Arrows[i];
            if ((a.Pos - curPos).sqrMagnitude > 256f && (a.Pos - candPos).sqrMagnitude > 256f)
            {
                continue;
            }

            float hitR = playerRadius + a.Radius + ArrowSafetyMargin;
            float comfortR = hitR + ArrowComfortExtra;

            float worstDMin = 999f;
            float worstT = ArrowLookaheadHorizon;

            // Segment 1a: moving at reliable (shooting) speed during [0, seg1EndSlow]
            if (seg1EndSlow > 0.005f)
            {
                CheckMovingSegmentAgainstArrow(a, curPos, velSlow, seg1EndSlow, hitR, camMinY, camMaxY, ref worstDMin, ref worstT);
                if (hasDualSpeed && seg1EndFast > 0.005f)
                {
                    CheckMovingSegmentAgainstArrow(a, curPos, velFast, seg1EndFast, hitR, camMinY, camMaxY, ref worstDMin, ref worstT);
                }
            }

            // Segment 2: holding at candPos during [seg1EndFast, ArrowLookaheadHorizon]
            if (seg1EndFast < ArrowLookaheadHorizon - 0.01f)
            {
                Vector2 bStart = PredictArrowPos(a, seg1EndFast, camMinY, camMaxY);
                Vector2 dp2 = bStart - candPos;
                Vector2 dv2 = a.Vel;
                float dv2Sq = dv2.sqrMagnitude;
                float remDur = ArrowLookaheadHorizon - seg1EndFast;
                float dt2 = dv2Sq > 1e-4f
                    ? Mathf.Clamp(-Vector2.Dot(dp2, dv2) / dv2Sq, 0f, remDur)
                    : 0f;

                if (!(dt2 <= 0.001f && Vector2.Dot(dp2, dv2) >= 0f && dp2.sqrMagnitude > hitR * hitR))
                {
                    float t2 = seg1EndFast + dt2;
                    Vector2 b2 = PredictArrowPos(a, t2, camMinY, camMaxY);
                    float d2 = Vector2.Distance(candPos, b2);
                    if (d2 < worstDMin)
                    {
                        worstDMin = d2;
                        worstT = t2;
                    }
                }
            }

            if (worstDMin < hitR)
            {
                float severity = 1f - (worstDMin / hitR);
                totalPenalty += (2000f + 1400f * severity) / (0.18f + worstT);
            }
            else if (worstDMin < comfortR)
            {
                float closeness = 1f - ((worstDMin - hitR) / (comfortR - hitR));
                totalPenalty += (260f * closeness) / (0.26f + worstT);
            }

            // Homing projectiles: keep moving away/perpendicular
            if (a.IsHoming)
            {
                float dCand = Vector2.Distance(a.Pos, candPos);
                if (dCand < 3.8f)
                {
                    totalPenalty += (3.8f - dCand) * 160f;
                }
            }
        }

        // 2. Falling Sky Projectiles (Cannonballs) — checked using reliableSpeed so mid-dodge shooting never traps us
        for (int i = 0; i < ActiveCannonballs.Count; i++)
        {
            CannonballHazard cb = ActiveCannonballs[i];
            float tRem = cb.ImpactElapsed - battleElapsed;
            if (tRem < -0.15f || tRem > 4.5f)
            {
                continue;
            }

            float safeR = cb.Radius + playerRadius + CannonballSafetyMargin;
            float tImpact = Mathf.Max(0f, tRem);

            // Worst-case position at impact (using slower reliableSpeed)
            Vector2 pImp = tArriveSlow <= tImpact ? candPos : (curPos + velSlow * tImpact);
            float distImp = Vector2.Distance(pImp, cb.Center);
            if (tImpact > 0.14f)
            {
                float tEarly = tImpact - 0.14f;
                Vector2 pEarly = tArriveSlow <= tEarly ? candPos : (curPos + velSlow * tEarly);
                distImp = Mathf.Min(distImp, Vector2.Distance(pEarly, cb.Center));
            }

            if (distImp < safeR)
            {
                float curDist = Vector2.Distance(curPos, cb.Center);
                float timeToExit = Mathf.Max(0f, safeR - curDist) / reliableSpeed;
                float slack = tImpact - timeToExit;
                float depth = 1f - (distImp / safeR);

                if (slack <= 0.70f || tImpact <= 1.45f)
                {
                    totalPenalty += (2100f + 1000f * depth) / (0.16f + tImpact);
                }
                else
                {
                    totalPenalty += (750f + 400f * depth) / (0.35f + tImpact);
                }
            }
            else if (tImpact < 0.45f)
            {
                float edgeBuf = safeR + 0.35f;
                if (distImp < edgeBuf)
                {
                    totalPenalty += 90f * (1f - (distImp - safeR) / 0.35f);
                }
            }
        }

        // 2b. Fallback for any RangeViz danger marker not registered via CannonballObj.Run
        if (FXMgr.I != null && FXMgr.I.RangeVizPool != null)
        {
            int cannonLayer = ColMgr.I != null ? ColMgr.I.GetGameLayer(GameLayerType.kCannonMarker) : -1;
            var rvPool = FXMgr.I.RangeVizPool;
            int rvCount = rvPool.Count;
            for (int i = 0; i < rvCount; i++)
            {
                RangeViz rv = rvPool[i];
                if (rv == null || rv.Col == null || !rv.Col.gameObject.activeInHierarchy)
                {
                    continue;
                }
                if (cannonLayer >= 0 && rv.Col.gameObject.layer != cannonLayer)
                {
                    continue;
                }

                Vector2 rvPos = rv.transform.position;
                if (IsCoveredByRegisteredCannonball(rvPos))
                {
                    continue;
                }

                float safeR = rv.Radius + playerRadius + CannonballSafetyMargin;
                float d = Vector2.Distance(candPos, rvPos);
                if (d < safeR)
                {
                    totalPenalty += (1600f + 700f * (1f - d / safeR));
                }
            }
        }

        // 3. Enemy Lasers — exact piecewise position at fire time (reliableSpeed)
        for (int i = 0; i < ActiveLasers.Count; i++)
        {
            LaserHazard lz = ActiveLasers[i];
            float tRem = lz.FireElapsed - battleElapsed;
            if (tRem < -0.25f || tRem > 3.5f)
            {
                continue;
            }

            Vector2 start = lz.StartXfm != null ? (Vector2)lz.StartXfm.position : lz.FallbackStart;
            float tFire = Mathf.Max(0f, tRem);
            Vector2 pFire = tArriveSlow <= tFire ? candPos : (curPos + velSlow * tFire);
            float perpDist = DistanceToRay(pFire, start, lz.Dir);
            float safeW = lz.HalfWidth + playerRadius + LaserSafetyMargin;

            if (perpDist < safeW)
            {
                float depth = 1f - (perpDist / safeW);
                totalPenalty += (1950f + 850f * depth) / (0.16f + tFire);
            }
        }

        // 4. Exact Enemy Punch-Zone Avoidance (at candPos + midpoint of path)
        totalPenalty += EvaluateEnemyDanger(candPos) * 1.25f;
        if (tArriveSlow > 0.20f)
        {
            Vector2 mid = Vector2.Lerp(curPos, candPos, 0.5f);
            totalPenalty += EvaluateEnemyDanger(mid) * 0.85f;
        }

        return totalPenalty;
    }

    private static void CheckMovingSegmentAgainstArrow(
        ArrowThreat a,
        Vector2 curPos,
        Vector2 playerVel,
        float segEnd,
        float hitR,
        float camMinY,
        float camMaxY,
        ref float worstDMin,
        ref float worstT)
    {
        Vector2 dp = a.Pos - curPos;
        Vector2 dv = a.Vel - playerVel;
        float dvSq = dv.sqrMagnitude;
        float t = dvSq > 1e-4f
            ? Mathf.Clamp(-Vector2.Dot(dp, dv) / dvSq, 0f, segEnd)
            : 0f;

        if (t <= 0.001f && Vector2.Dot(dp, dv) >= 0f && dp.sqrMagnitude > hitR * hitR)
        {
            return;
        }

        Vector2 p = curPos + playerVel * t;
        Vector2 b = PredictArrowPos(a, t, camMinY, camMaxY);
        float d = Vector2.Distance(p, b);
        if (d < worstDMin)
        {
            worstDMin = d;
            worstT = t;
        }
    }

    private static Vector2 PredictArrowPos(ArrowThreat a, float t, float camMinY, float camMaxY)
    {
        Vector2 p = a.Pos + a.Vel * t;
        if (a.BouncesY)
        {
            if (p.y < camMinY)
            {
                p.y = camMinY + (camMinY - p.y);
            }
            else if (p.y > camMaxY)
            {
                p.y = camMaxY - (p.y - camMaxY);
            }
        }
        return p;
    }

    private static bool IsCoveredByRegisteredCannonball(Vector2 pos)
    {
        for (int i = 0; i < ActiveCannonballs.Count; i++)
        {
            if ((ActiveCannonballs[i].Center - pos).sqrMagnitude < 0.25f)
            {
                return true;
            }
        }
        return false;
    }

    private static float DistanceToRay(Vector2 point, Vector2 origin, Vector2 dir)
    {
        Vector2 rel = point - origin;
        float proj = Vector2.Dot(rel, dir);
        if (proj < 0f)
        {
            return rel.magnitude;
        }
        Vector2 closest = origin + dir * proj;
        return Vector2.Distance(point, closest);
    }

    /// <summary>
    /// Exact 360-degree punch-zone avoidance matching GridPieceObj.IsPlayerInRange():
    ///   punchRadius = GridHeight * 0.5f + 1.5f
    /// Plus extra downward-march buffer for enemies directly above us.
    /// </summary>
    private static float EvaluateEnemyDanger(Vector2 pos)
    {
        var pieces = BattleSaveData.I.Pieces;
        if (pieces == null || pieces.Count == 0)
        {
            return 0f;
        }

        float penalty = 0f;
        for (int i = 0; i < pieces.Count; i++)
        {
            GridPieceInst inst = pieces[i];
            if (IsHarmlessPiece(inst))
            {
                continue;
            }

            float punchR = GetEnemyPunchRadius(inst);
            float bossExtra = inst.Type.IsBoss() ? BossExtraPunchBuffer : 0f;
            float safeCircleR = punchR + EnemyPunchExtraCircle + bossExtra;

            Vector2 ePos = inst.Obj.transform.position;
            float dx = ePos.x - pos.x;
            float dy = ePos.y - pos.y; // positive = enemy is ABOVE player
            float distSq = dx * dx + dy * dy;

            if (distSq < safeCircleR * safeCircleR)
            {
                float dist = Mathf.Sqrt(distSq);
                if (dist < punchR + 0.15f)
                {
                    // CRITICAL: Inside or right at the enemy's instant melee punch radius!
                    float depth = 1f - (dist / (punchR + 0.15f));
                    penalty += 2600f + 1600f * depth;
                }
                else
                {
                    // Inside safety cushion outside punch radius
                    float depth = 1f - ((dist - (punchR + 0.15f)) / (safeCircleR - (punchR + 0.15f)));
                    penalty += 900f * depth + 180f;
                }
            }
            else if (dy > 0.25f)
            {
                // Enemy is directly above us and marching down: keep extra vertical corridor clear
                float overheadY = punchR + EnemyPunchExtraOverhead + bossExtra;
                float overheadX = punchR + 0.55f + bossExtra;
                float absDx = Mathf.Abs(dx);
                if (dy < overheadY && absDx < overheadX)
                {
                    float penY = 1f - (dy / overheadY);
                    float penX = 1f - (absDx / overheadX);
                    penalty += 750f * Mathf.Max(penY, penX) + 160f;
                }
            }
        }
        return penalty;
    }

    private static Vector2 ResolveTacticalGoal(
        Vector2 curPos,
        Vector2 origTgtPos,
        float attackY,
        float now,
        float minX,
        float maxX,
        float minY,
        float maxY)
    {
        if (_hasTacticalGoal && (now - _lastTacticalEvalTime) < TacticalReevalInterval)
        {
            return _tacticalGoal;
        }

        _lastTacticalEvalTime = now;
        float volleyDmg = RadicalBrain.EstimateVolleyDamage();

        // 1. Scan approaching enemies early, separating killable/boss threats vs skipped tanks
        FindApproachingThreats(curPos, attackY, volleyDmg, out GridPieceInst killableThreat, out GridPieceInst skippedTank);

        // 2. If there is an urgent killable threat or Mini-Boss, stand safely outside its punch radius in front of it
        if (killableThreat != null && killableThreat.Obj != null)
        {
            Vector2 ePos = killableThreat.Obj.transform.position;
            float punchR = GetEnemyPunchRadius(killableThreat);
            bool isBoss = killableThreat.Type.IsBoss();
            if (TryFindDirectIntercept(curPos, ePos, punchR, isBoss, minX, maxX, minY, maxY, out Vector2 interceptPos))
            {
                _tacticalGoal = interceptPos;
                _hasTacticalGoal = true;
                return interceptPos;
            }
        }

        // 3. Allow collecting a nearby safe pickup when no urgent enemy needs intercepting
        if ((origTgtPos - curPos).sqrMagnitude > 0.35f && Vector2.Distance(curPos, origTgtPos) < 6.0f)
        {
            Vector2 clampedOrig = ClampToArena(origTgtPos, minX, maxX, minY, maxY);
            if (EvaluateEnemyDanger(clampedOrig) < 10f)
            {
                _tacticalGoal = clampedOrig;
                _hasTacticalGoal = true;
                return clampedOrig;
            }
        }

        // 4. Pick the best open-lane / flanking vantage point
        Vector2 bestPos = curPos;
        float bestScore = RadicalBrain.EvaluateBestPositionScore(curPos, volleyDmg) + 8f;

        if (skippedTank != null && skippedTank.Obj != null)
        {
            Vector2 tPos = skippedTank.Obj.transform.position;
            float tPunchR = GetEnemyPunchRadius(skippedTank);
            if (Mathf.Abs(tPos.x - curPos.x) < tPunchR + 0.5f)
            {
                bestScore -= 25f;
            }

            float flankX1 = tPunchR + 1.25f;
            float flankX2 = tPunchR + 2.55f;
            float[] dxFlank = { -flankX1, flankX1, -flankX2, flankX2 };
            float[] dyFlank = { 1.0f, 2.5f, -(tPunchR + 1.4f) };
            for (int ix = 0; ix < dxFlank.Length; ix++)
            {
                for (int iy = 0; iy < dyFlank.Length; iy++)
                {
                    Vector2 cand = ClampToArena(new Vector2(tPos.x + dxFlank[ix], tPos.y + dyFlank[iy]), minX, maxX, minY, maxY);
                    EvaluateVantageCandidate(curPos, cand, volleyDmg, skippedTank, ref bestPos, ref bestScore);
                }
            }
        }

        float[] yBands =
        {
            minY + 0.35f,
            Mathf.Clamp(attackY + 1.8f, minY, maxY),
            Mathf.Clamp(attackY + 3.6f, minY, maxY)
        };
        const int xSamples = 5;
        for (int iy = 0; iy < yBands.Length; iy++)
        {
            for (int ix = 0; ix < xSamples; ix++)
            {
                float tx = (float)ix / (xSamples - 1);
                float cx = Mathf.Lerp(minX + 0.45f, maxX - 0.45f, tx);
                Vector2 cand = new Vector2(cx, yBands[iy]);
                EvaluateVantageCandidate(curPos, cand, volleyDmg, skippedTank, ref bestPos, ref bestScore);
            }
        }

        _tacticalGoal = bestPos;
        _hasTacticalGoal = true;
        return bestPos;
    }

    private static void EvaluateVantageCandidate(
        Vector2 curPos,
        Vector2 cand,
        float volleyDmg,
        GridPieceInst skippedTank,
        ref Vector2 bestPos,
        ref float bestScore)
    {
        if (EvaluateEnemyDanger(cand) > 10f)
        {
            return;
        }

        float dist = Vector2.Distance(curPos, cand);
        float shotScore = RadicalBrain.EvaluateBestPositionScore(cand, volleyDmg);
        float totalScore = shotScore - dist * 1.35f;

        if (skippedTank != null && skippedTank.Obj != null)
        {
            Vector2 tPos = skippedTank.Obj.transform.position;
            if (cand.y < tPos.y && Mathf.Abs(cand.x - tPos.x) < 2.2f)
            {
                totalScore -= 22f;
            }
        }

        if (totalScore > bestScore)
        {
            bestScore = totalScore;
            bestPos = cand;
        }
    }

    private static void FindApproachingThreats(
        Vector2 curPos,
        float attackY,
        float volleyDmg,
        out GridPieceInst bestKillable,
        out GridPieceInst bestSkippedTank)
    {
        bestKillable = null;
        bestSkippedTank = null;

        var pieces = BattleSaveData.I.Pieces;
        if (pieces == null || pieces.Count == 0)
        {
            return;
        }

        float bestKillableUrgency = float.PositiveInfinity;
        float bestTankUrgency = float.PositiveInfinity;

        for (int i = 0; i < pieces.Count; i++)
        {
            GridPieceInst inst = pieces[i];
            if (IsHarmlessPiece(inst) || !inst.CanBeDamaged())
            {
                continue;
            }
            if (inst.Type.ShouldNotHit() || inst.Obj.ShouldAIIgnore())
            {
                continue;
            }

            Vector2 ePos = inst.Obj.transform.position;
            bool isBoss = inst.Type.IsBoss();
            bool tank = RadicalBrain.IsTankEnemy(inst, volleyDmg);

            if (isBoss || !tank)
            {
                float maxYRange = isBoss ? 9.5f : 7.5f;
                if (ePos.y > attackY + maxYRange && ePos.y > curPos.y + maxYRange)
                {
                    continue;
                }
                float urgency = ePos.y + Mathf.Abs(ePos.x - curPos.x) * 0.15f - (isBoss ? 2.0f : 0f);
                if (urgency < bestKillableUrgency)
                {
                    bestKillableUrgency = urgency;
                    bestKillable = inst;
                }
            }
            else
            {
                if (ePos.y > attackY + 8.5f)
                {
                    continue;
                }
                float urgency = ePos.y + Mathf.Abs(ePos.x - curPos.x) * 0.2f;
                if (urgency < bestTankUrgency)
                {
                    bestTankUrgency = urgency;
                    bestSkippedTank = inst;
                }
            }
        }
    }

    private static bool TryFindDirectIntercept(
        Vector2 curPos,
        Vector2 ePos,
        float punchR,
        bool isBoss,
        float minX,
        float maxX,
        float minY,
        float maxY,
        out Vector2 target)
    {
        float safeY1 = -(punchR + EnemyPunchExtraOverhead + (isBoss ? 0.9f : 0.35f));
        float safeY2 = safeY1 - 1.0f;
        float[] dxOffsets = { 0f, -1.3f, 1.3f, -2.6f, 2.6f };
        float[] dyOffsets = { safeY1, safeY2 };

        for (int iy = 0; iy < dyOffsets.Length; iy++)
        {
            float cy = Mathf.Clamp(ePos.y + dyOffsets[iy], minY, maxY);
            for (int ix = 0; ix < dxOffsets.Length; ix++)
            {
                float cx = Mathf.Clamp(ePos.x + dxOffsets[ix], minX, maxX);
                Vector2 cand = new Vector2(cx, cy);
                if (EvaluateEnemyDanger(cand) < 10f)
                {
                    target = cand;
                    return true;
                }
            }
        }

        target = curPos;
        return false;
    }

    private static Vector2 ClampToArena(Vector2 p, float minX, float maxX, float minY, float maxY)
    {
        return new Vector2(
            Mathf.Clamp(p.x, minX, maxX),
            Mathf.Clamp(p.y, minY, maxY));
    }
}
