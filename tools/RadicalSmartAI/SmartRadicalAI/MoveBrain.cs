using System;
using System.Collections.Generic;
using UnityEngine;

namespace SmartRadicalAI;

public static class MoveBrain
{
    // Space-time pocket dodge tuning
    // Short receding horizon (1.9s-2.0s) is CRUCIAL for multi-wave staggered Boss shields (kWideShield):
    // looking 7s ahead sees wave 2+3 blocking every lane and tricks AI into tanking wave 1!
    private const float ArrowMoveHorizon = 1.6f;
    private const float ArrowHoldHorizon = 1.9f;
    private const float WideShieldHoldHorizon = 2.0f;
    private const float BasePlayerRadius = 0.36f;
    private const float ArrowSafetyMargin = 0.22f;
    private const float ArrowComfortExtra = 0.40f;
    private const float CannonballSafetyMargin = 0.42f;
    private const float LaserSafetyMargin = 0.42f;
    private const float TacticalReevalInterval = 0.20f;

    // Extra safety padding on top of GridPieceObj.IsPlayerInRange()'s exact punch radius (GridHeight * 0.5f + 1.5f)
    private const float EnemyPunchExtraCircle = 0.90f;
    private const float EnemyPunchExtraOverhead = 1.85f;
    private const float BossExtraPunchBuffer = 0.55f;

    private const int NumAngles = 16;
    private const int MaxArrows = 128;
    private const int MaxCannonballs = 64;
    private const int MaxLasers = 32;
    private const int MaxCandidates = 224;
    private const int MaxSafePickups = 64;

    private struct SafePickup
    {
        public Vector2 Pos;
        public float BaseValue;
        public bool IsUrgent;
        public bool IsXp;
    }

    private struct ArrowThreat
    {
        public ArrowType Type;
        public Vector2 Pos;
        public Vector2 Vel;
        public Vector2 VelDir;
        public float Speed;
        // Oriented 2D bounding box (captures wide horizontal shields like kWideShield / kWave accurately!)
        public Vector2 Right;
        public Vector2 Up;
        public float HalfW;
        public float HalfH;
        public float BoundRadius;
        public bool IsHoming;
        public bool BouncesY;
        public bool BouncesX;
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
    // Includes 0.48f micro-dodge ring to slip cleanly between dense kSpireSpike / kEvilBall patterns
    private static readonly float[] RingRadii = { 0.48f, 0.95f, 1.85f, 3.00f, 4.20f };

    // Pre-allocated buffers (zero per-frame GC)
    private static readonly ArrowThreat[] Arrows = new ArrowThreat[MaxArrows];
    private static int _arrowCount;

    private static readonly Vector2[] Candidates = new Vector2[MaxCandidates];
    private static int _candidateCount;

    private static readonly SafePickup[] SafePickups = new SafePickup[MaxSafePickups];
    private static int _safePickupCount;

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
    private static string _lastGoalKind = "init";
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
    /// Compact hit telemetry hooked at the start of Player.Damage(float amt, PieceDmgType dmgType).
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
            float nearArrowObb = 999f;
            string nearArrowInfo = "none";
            for (int i = 0; i < _arrowCount; i++)
            {
                float obbD = DistanceToOBB(curPos, Arrows[i].Pos, Arrows[i].Right, Arrows[i].Up, Arrows[i].HalfW, Arrows[i].HalfH);
                if (obbD < nearArrowObb)
                {
                    nearArrowObb = obbD;
                    nearArrowDist = Vector2.Distance(curPos, Arrows[i].Pos);
                    nearArrowInfo = $"{Arrows[i].Type}(box={Arrows[i].HalfW:F2}x{Arrows[i].HalfH:F2},v={Arrows[i].Speed:F1},dir=({Arrows[i].VelDir.x:F1},{Arrows[i].VelDir.y:F1}))";
                }
            }

            float nearEnemyDist = 999f;
            float nearEnemyPunchR = 0f;
            string nearEnemyName = "none";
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
                        nearEnemyName = inst.Type.ToString();
                    }
                }
            }

            Debug.Log(
                $"[SmartRadicalAI] HIT type={dmgType} amt={amt:F0} pos=({curPos.x:F2},{curPos.y:F2}) " +
                $"tgt=({_lastChosenTarget.x:F2},{_lastChosenTarget.y:F2}) goal={_lastGoalKind} spd={baseSpd:F1}/{shootSpd:F1} ballState={ballState} " +
                $"arrows={_arrowCount}[{nearArrowInfo} ctr={nearArrowDist:F2} obb={nearArrowObb:F2}] " +
                $"nearEnemy={nearEnemyName}@{nearEnemyDist:F2}(punchR={nearEnemyPunchR:F2}) cbs={ActiveCannonballs.Count} lasers={ActiveLasers.Count}");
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
                Debug.Log("[SmartRadicalAI] Custom Move AI (Space-Time OBB Dodge v5) is ACTIVE!");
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

            // 2. Build candidate pockets (stay, goal, horizontal sidesteps, wide-shield clears, cannonball exits, radial rings)
            BuildCandidatePockets(curPos, goalPos, playerRadius, battleElapsed, minX, maxX, minY, maxY);

            // 3. Pick best pocket using exact OBB space-time evaluation with sidestep preference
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
            float multiExtra = player.CharControllers.Length > 1 ? 0.14f : 0f;
            r = Mathf.Max(r, Mathf.Min(0.72f, maxDist + 0.16f + multiExtra));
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
                float spd = vel.magnitude;
                Vector2 velDir = spd > 1e-4f ? vel / spd : Vector2.down;

                // Read EXACT 2D/3D hitbox shape from ArrowObj.DmgCol + ArrowObj.Col!
                // Project all 3 local axes of 3D BoxCollider onto XY so rotated/Z-oriented shields are measured accurately.
                Vector2 right = Vector2.right;
                Vector2 up = Vector2.up;
                float halfW = 0.25f;
                float halfH = 0.25f;
                bool usedAxisAligned2D = false;

                if (arrow.DmgCol != null && arrow.DmgCol.enabled)
                {
                    Transform xfm = arrow.DmgCol.transform;
                    Vector3 sc = xfm.lossyScale;

                    if (arrow.DmgCol is BoxCollider bc)
                    {
                        Vector3 wc = xfm.TransformPoint(bc.center);
                        pos = new Vector2(wc.x, wc.y);

                        // World-space half-extents of the 3D OBB projected onto 2D XY plane
                        Vector3 ax = xfm.right * (Mathf.Abs(bc.size.x * sc.x) * 0.5f);
                        Vector3 ay = xfm.up * (Mathf.Abs(bc.size.y * sc.y) * 0.5f);
                        Vector3 az = xfm.forward * (Mathf.Abs(bc.size.z * sc.z) * 0.5f);

                        float extX = Mathf.Abs(ax.x) + Mathf.Abs(ay.x) + Mathf.Abs(az.x);
                        float extY = Mathf.Abs(ax.y) + Mathf.Abs(ay.y) + Mathf.Abs(az.y);
                        halfW = Mathf.Max(0.22f, extX);
                        halfH = Mathf.Max(0.22f, extY);
                        usedAxisAligned2D = true;
                    }
                    else if (arrow.DmgCol is SphereCollider sph)
                    {
                        Vector3 wc = xfm.TransformPoint(sph.center);
                        pos = new Vector2(wc.x, wc.y);
                        float r = Mathf.Max(0.22f, sph.radius * Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.y)));
                        halfW = r;
                        halfH = r;
                        usedAxisAligned2D = true;
                    }
                    else
                    {
                        pos = new Vector2(xfm.position.x, xfm.position.y);
                        Vector2 xfmRight = new Vector2(xfm.right.x, xfm.right.y);
                        Vector2 xfmUp = new Vector2(xfm.up.x, xfm.up.y);
                        if (xfmRight.sqrMagnitude > 1e-4f) right = xfmRight.normalized;
                        if (xfmUp.sqrMagnitude > 1e-4f) up = xfmUp.normalized;
                        halfW = Mathf.Max(0.25f, Mathf.Abs(sc.x) * 0.5f);
                        halfH = Mathf.Max(0.25f, Mathf.Abs(sc.y) * 0.5f);
                    }
                }

                // Cross-check with Collider2D (arrow.Col.bounds is NOT stripped in Unity and catches exact 2D width/height!)
                if (arrow.Col != null && arrow.Col.enabled)
                {
                    Bounds b2 = arrow.Col.bounds;
                    if (b2.extents.x > 0.05f || b2.extents.y > 0.05f)
                    {
                        if (!usedAxisAligned2D)
                        {
                            right = Vector2.right;
                            up = Vector2.up;
                            pos = new Vector2(b2.center.x, b2.center.y);
                        }
                        halfW = Mathf.Max(halfW, b2.extents.x);
                        halfH = Mathf.Max(halfH, b2.extents.y);
                    }
                }

                // Safety floors based on real Player.log hit telemetry:
                // kWideShield hits occur up to |dy| ~ 1.20 from center even though raw collider height reports 0.22!
                // Raising HalfH to 0.72 (without inflating HalfW) keeps vertical gaps open while preventing
                // AI from dashing horizontally too early across the front/back face of a wide shield.
                if (arrow.Type == ArrowType.kWideShield)
                {
                    if (Mathf.Max(halfW, halfH) < 0.80f)
                    {
                        right = new Vector2(-velDir.y, velDir.x);
                        up = velDir;
                        halfW = Mathf.Max(halfW, 1.45f);
                    }
                    halfH = Mathf.Max(halfH, 0.72f);
                }
                else if (arrow.Type == ArrowType.kShield)
                {
                    if (Mathf.Max(halfW, halfH) < 0.55f)
                    {
                        right = new Vector2(-velDir.y, velDir.x);
                        up = velDir;
                        halfW = Mathf.Max(halfW, 0.75f);
                    }
                    halfH = Mathf.Max(halfH, 0.55f);
                }

                Arrows[_arrowCount++] = new ArrowThreat
                {
                    Type = arrow.Type,
                    Pos = pos,
                    Vel = vel,
                    VelDir = velDir,
                    Speed = spd,
                    Right = right,
                    Up = up,
                    HalfW = Mathf.Clamp(halfW, 0.22f, 5.5f),
                    HalfH = Mathf.Clamp(halfH, 0.22f, 5.5f),
                    BoundRadius = Mathf.Sqrt(halfW * halfW + halfH * halfH),
                    IsHoming = arrow.Type == ArrowType.kHoming || arrow.Type == ArrowType.kHomingRock,
                    BouncesY = arrow.Type == ArrowType.kEvilBall || arrow.Type == ArrowType.kBigEvilBall,
                    BouncesX = arrow.Type == ArrowType.kWideShield || arrow.Type == ArrowType.kWave
                };
            }
        }
    }

    private static float DistanceToOBB(Vector2 point, Vector2 center, Vector2 right, Vector2 up, float halfW, float halfH)
    {
        Vector2 rel = point - center;
        float lx = Vector2.Dot(rel, right);
        float ly = Vector2.Dot(rel, up);
        float dx = Mathf.Max(0f, Mathf.Abs(lx) - halfW);
        float dy = Mathf.Max(0f, Mathf.Abs(ly) - halfH);
        return Mathf.Sqrt(dx * dx + dy * dy);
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

        // 2: Previous chosen pocket
        if (_hasLastChosenTarget)
        {
            AddCandidate(_lastChosenTarget, minX, maxX, minY, maxY);
        }

        // 3: Explicit pure horizontal SIDESTEPS at current Y + FULL-WIDTH & FORWARD-PUSH arena sweep
        //    so AI ALWAYS sees open gaps across the entire arena AND forward push lanes above incoming shields!
        float[] sideOffsets = { -1.1f, 1.1f, -2.2f, 2.2f, -3.5f, 3.5f, -5.0f, 5.0f };
        for (int i = 0; i < sideOffsets.Length; i++)
        {
            AddCandidate(new Vector2(curPos.x + sideOffsets[i], curPos.y), minX, maxX, minY, maxY);
        }

        // Full-width horizontal lane scan at current Y, mid-push Y, and high-push Y
        // Cap forward push safely below FrontEnemyY so AI never walks up into the enemy horde (e.g. y=+5)!
        float safeCeilingY = maxY;
        if (GridMgr.I != null)
        {
            safeCeilingY = Mathf.Clamp(GridMgr.I.FrontEnemyY - 3.2f, minY + 1.0f, maxY);
        }
        float pushY1 = Mathf.Clamp(Mathf.Max(curPos.y + 1.8f, minY + 2.4f), minY, safeCeilingY);
        float pushY2 = Mathf.Clamp(Mathf.Max(curPos.y + 3.6f, minY + 4.4f), minY, safeCeilingY);
        const int widthLanes = 9;
        for (int i = 0; i < widthLanes; i++)
        {
            float laneX = Mathf.Lerp(minX + 0.35f, maxX - 0.35f, (float)i / (widthLanes - 1));
            AddCandidate(new Vector2(laneX, curPos.y), minX, maxX, minY, maxY);
            if (Mathf.Abs(pushY1 - curPos.y) > 0.35f)
            {
                AddCandidate(new Vector2(laneX, pushY1), minX, maxX, minY, maxY);
            }
            if (pushY2 > pushY1 + 0.7f)
            {
                AddCandidate(new Vector2(laneX, pushY2), minX, maxX, minY, maxY);
            }
        }

        // 4: Exact edge-clearing pockets for the 2 closest approaching arrows / wide shields
        int nearA1 = -1;
        int nearA2 = -1;
        float d1 = 999f;
        float d2 = 999f;
        for (int i = 0; i < _arrowCount; i++)
        {
            Vector2 dp = Arrows[i].Pos - curPos;
            if (Vector2.Dot(dp, Arrows[i].Vel) > 0.35f)
            {
                continue;
            }
            float obbD = DistanceToOBB(curPos, Arrows[i].Pos, Arrows[i].Right, Arrows[i].Up, Arrows[i].HalfW, Arrows[i].HalfH);
            if (obbD < d1)
            {
                d2 = d1;
                nearA2 = nearA1;
                d1 = obbD;
                nearA1 = i;
            }
            else if (obbD < d2)
            {
                d2 = obbD;
                nearA2 = i;
            }
        }
        AddSmartArrowClears(nearA1, curPos, playerRadius, minX, maxX, minY, maxY);
        AddSmartArrowClears(nearA2, curPos, playerRadius, minX, maxX, minY, maxY);

        // 5: Shortest radial exits for any Cannonball we are currently inside or near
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

        // 6: 4 radial rings around curPos (16 angles x 4 radii = 64 pockets)
        for (int r = 0; r < RingRadii.Length; r++)
        {
            float rad = RingRadii[r];
            for (int a = 0; a < NumAngles; a++)
            {
                AddCandidate(curPos + RingDirs[a] * rad, minX, maxX, minY, maxY);
            }
        }
    }

    private static void AddSmartArrowClears(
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

        // Project player onto the box's horizontal/perpendicular axis to jump cleanly past its ACTUAL edge!
        Vector2 perp = new Vector2(-a.VelDir.y, a.VelDir.x);
        float halfSpanPerp = Mathf.Abs(Vector2.Dot(a.Right, perp)) * a.HalfW
                           + Mathf.Abs(Vector2.Dot(a.Up, perp)) * a.HalfH;
        float clearDist = halfSpanPerp + playerRadius + ArrowSafetyMargin + 0.55f;

        // Compute the line passing through arrow center along perp, and jump to both clear sides at curPos's projection
        float alongVel = Vector2.Dot(curPos - a.Pos, a.VelDir);
        Vector2 projCenter = a.Pos + a.VelDir * alongVel;

        AddCandidate(projCenter + perp * clearDist, minX, maxX, minY, maxY);
        AddCandidate(projCenter - perp * clearDist, minX, maxX, minY, maxY);

        // Also forward-diagonal (weave past the edge and UP behind its tail so it can never hit us!)
        AddCandidate(projCenter + perp * clearDist - a.VelDir * 1.4f, minX, maxX, minY, maxY);
        AddCandidate(projCenter - perp * clearDist - a.VelDir * 1.4f, minX, maxX, minY, maxY);
        AddCandidate(projCenter + perp * clearDist - a.VelDir * 3.0f, minX, maxX, minY, maxY);
        AddCandidate(projCenter - perp * clearDist - a.VelDir * 3.0f, minX, maxX, minY, maxY);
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
        float camMinX = CamMgr.I != null ? CamMgr.I.GetMinX() - 1.25f : minX - 1.5f;
        float camMaxX = CamMgr.I != null ? CamMgr.I.GetMaxX() + 1.25f : maxX + 1.5f;
        float camMinY = CamMgr.I != null ? CamMgr.I.GetMinY() : minY - 1f;
        float camMaxY = CamMgr.I != null ? CamMgr.I.GetMaxY() : maxY + 8f;

        // Determine if there is an ACTUAL nearby/approaching projectile threat (NOT a distant arrow at top of screen!).
        // This prevents wallPenalty from blocking gem collection near minY when the lower arena is completely safe.
        bool hasNearbyThreat = ActiveCannonballs.Count > 0 || ActiveLasers.Count > 0;
        bool hasWideShieldThreat = false;
        for (int i = 0; i < _arrowCount; i++)
        {
            ArrowThreat a = Arrows[i];
            float dObb = DistanceToOBB(curPos, a.Pos, a.Right, a.Up, a.HalfW, a.HalfH);
            if (dObb < 6.0f && Vector2.Dot(curPos - a.Pos, a.VelDir) > -1.0f)
            {
                hasNearbyThreat = true;
                if (a.Type == ArrowType.kWideShield || a.Type == ArrowType.kWave)
                {
                    hasWideShieldThreat = true;
                }
            }
        }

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
                camMinX,
                camMaxX,
                camMinY,
                camMaxY);

            // Goal proximity reward (stronger when no nearby bullet threat so AI walks decisively onto gems!)
            float distGoal = Vector2.Distance(cand, goalPos);
            float goalReward = -distGoal * (hasNearbyThreat ? 5.0f : 12.0f);

            // Prefer crisp minimal sidesteps over wild running
            float travelCost = moveDist * 1.4f;

            // Gentle commitment bonus to prevent left-right oscillation (disabled when candidate has imminent hazard!)
            float commitBonus = 0f;
            if (_hasLastChosenTarget && hazard < 150f)
            {
                float dPrev = Vector2.Distance(cand, _lastChosenTarget);
                if (dPrev < 0.70f)
                {
                    commitBonus = 8f * (1f - dPrev / 0.70f);
                }
            }

            // Anti-wall & anti-bottom-retreat penalty ONLY when an actual projectile threat is nearby!
            // When safe (hasNearbyThreat == false), wallPenalty = 0 so AI freely sweeps gems right on minY/minX/maxX.
            float wallPenalty = 0f;
            float forwardBonus = 0f;
            if (hasNearbyThreat)
            {
                float minWallX = Mathf.Min(cand.x - minX, maxX - cand.x);
                if (minWallX < 0.90f)
                {
                    wallPenalty += (0.90f - minWallX) * 24f;
                }
                float distBottom = cand.y - minY;
                float bottomBuf = hasWideShieldThreat ? 2.40f : 1.60f;
                if (distBottom < bottomBuf)
                {
                    wallPenalty += (bottomBuf - distBottom) * (hasWideShieldThreat ? 75f : 32f);
                }
                // Extra corner-trap penalty: getting pinned at (minX/maxX, minY) halves escape angles in bullet storms
                if (minWallX < 1.20f && distBottom < 1.40f)
                {
                    wallPenalty += 45f;
                }
                if (curPos.y < minY + 3.2f && cand.y < curPos.y - 0.25f)
                {
                    wallPenalty += (curPos.y - cand.y) * 50f;
                }
                if (hazard < 30f && curPos.y < minY + 3.5f && cand.y > curPos.y + 0.4f)
                {
                    forwardBonus = Mathf.Min(30f, (cand.y - curPos.y) * 10f);
                }
            }

            float score = -hazard + goalReward - travelCost + commitBonus - wallPenalty + forwardBonus;

            // Opportunistic pickup bonus: when multiple pockets are equally safe,
            // gently prefer the side that sweeps through nearby safe gems/health/fusers!
            if (_safePickupCount > 0 && hazard < 50f)
            {
                float pickupBonus = 0f;
                for (int p = 0; p < _safePickupCount; p++)
                {
                    float dSq = (SafePickups[p].Pos - cand).sqrMagnitude;
                    if (dSq < 4.0f) // within 2.0 units
                    {
                        float proximity = 1f - (Mathf.Sqrt(dSq) * 0.5f);
                        float weight = SafePickups[p].IsUrgent ? 18f : Mathf.Min(10f, SafePickups[p].BaseValue * 0.35f);
                        pickupBonus += proximity * weight;
                        if (pickupBonus >= 24f)
                        {
                            pickupBonus = 24f;
                            break;
                        }
                    }
                }
                score += pickupBonus;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestTarget = cand;
            }
        }

        return bestTarget;
    }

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
        float camMinX,
        float camMaxX,
        float camMinY,
        float camMaxY)
    {
        float totalPenalty = 0f;
        // Use actual current movement speed (shooting vs idle) instead of taking the pessimistic union of both speeds,
        // which doubled the swept collision footprint of moving candidates in 50+ arrow bullet storms and caused paralysis.
        bool isShooting = BallMgr.I != null && (int)BallMgr.I.GetBallState() != 0;
        float activeSpeed = isShooting ? reliableSpeed : fastSpeed;
        float tArriveActive = isShooting ? tArriveSlow : tArriveFast;
        float seg1EndActive = Mathf.Min(tArriveActive, ArrowMoveHorizon);
        Vector2 velActive = moveDir * activeSpeed;
        Vector2 velSlow = moveDir * reliableSpeed;
        bool isMoving = moveDir.sqrMagnitude > 0.01f;

        // 1. Flying Arrows & Wide Boss Shields — exact OBB distance over moving + holding segments.
        // In ultra-dense bullet storms (>=35 arrows), use a tight 1.05s horizon for normal needles
        // so distant wave-3 needles never drown out micro-dodging the imminent wave!
        float normalHoldHorizon = _arrowCount >= 35 ? 1.05f : ArrowHoldHorizon;

        for (int i = 0; i < _arrowCount; i++)
        {
            ArrowThreat a = Arrows[i];
            float holdHorizon = (a.Type == ArrowType.kWideShield || a.Type == ArrowType.kWave)
                ? WideShieldHoldHorizon
                : normalHoldHorizon;
            float cullR = a.BoundRadius + 22f;
            if ((a.Pos - curPos).sqrMagnitude > cullR * cullR && (a.Pos - candPos).sqrMagnitude > cullR * cullR)
            {
                continue;
            }

            // Clear margin outside the OBB surface
            float hitClear = playerRadius + ArrowSafetyMargin;
            float comfortClear = hitClear + ArrowComfortExtra;

            float worstDMin = 999f;
            float worstT = holdHorizon;

            // Segment 1: moving from curPos -> candPos at activeSpeed
            if (seg1EndActive > 0.005f)
            {
                CheckMovingSegmentAgainstArrowOBB(a, curPos, velActive, seg1EndActive, hitClear, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
            }

            // Segment 2: holding at candPos during [seg1EndActive, holdHorizon]
            if (seg1EndActive < holdHorizon - 0.01f)
            {
                CheckHoldAgainstArrowOBB(a, candPos, seg1EndActive, holdHorizon, hitClear, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
            }

            if (worstDMin < hitClear)
            {
                float severity = 1f - (worstDMin / hitClear);
                // Steep quadratic time-urgency: dodging an imminent wave (t=0.3s -> ~10,000 penalty)
                // ALWAYS overwhelms a later staggered wave (t=1.8s -> ~500 penalty), so AI weaves wave-by-wave!
                totalPenalty += (2600f + 1400f * severity) / (0.15f + worstT * worstT * 1.6f);
            }
            else if (worstDMin < comfortClear)
            {
                float closeness = 1f - ((worstDMin - hitClear) / (comfortClear - hitClear));
                totalPenalty += (180f * closeness) / (0.25f + worstT * 0.60f);
            }

            // Strongly discourage running IN THE SAME DIRECTION as a nearby approaching arrow/shield (retreating straight backward!)
            if (isMoving && a.Speed > 0.2f)
            {
                float curObb = DistanceToOBB(curPos, a.Pos, a.Right, a.Up, a.HalfW, a.HalfH);
                if (curObb < 6.5f && Vector2.Dot(curPos - a.Pos, a.VelDir) > -0.5f)
                {
                    float alongArrow = Vector2.Dot(moveDir, a.VelDir);
                    if (alongArrow > 0.45f)
                    {
                        totalPenalty += (alongArrow - 0.45f) * 260f;
                    }
                }
            }

            if (a.IsHoming)
            {
                float dCand = Vector2.Distance(a.Pos, candPos);
                if (dCand < 3.8f)
                {
                    totalPenalty += (3.8f - dCand) * 160f;
                }
            }
        }

        // 2. Falling Sky Projectiles (Cannonballs) — exact time-to-impact vs reliableSpeed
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
                    totalPenalty += (3600f + 1400f * depth) / (0.18f + tImpact);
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

        // 3. Enemy Lasers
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
                totalPenalty += (1950f + 850f * depth) / (0.18f + tFire);
            }
        }

        // 4. Exact Enemy Punch-Zone Avoidance (at candPos + multi-point sampling along the movement path!)
        //    Sampling every ~1.6 units prevents long horizontal dashes from cutting straight through an enemy's punch zone!
        totalPenalty += EvaluateEnemyDanger(candPos) * 1.25f;
        float pathLen = Vector2.Distance(curPos, candPos);
        if (pathLen > 1.2f)
        {
            int samples = Mathf.Clamp(Mathf.CeilToInt(pathLen / 1.6f) - 1, 1, 5);
            float worstPathDanger = 0f;
            for (int s = 1; s <= samples; s++)
            {
                float frac = (float)s / (samples + 1);
                Vector2 pt = Vector2.Lerp(curPos, candPos, frac);
                float d = EvaluateEnemyDanger(pt);
                if (d > worstPathDanger)
                {
                    worstPathDanger = d;
                }
            }
            totalPenalty += worstPathDanger * 1.15f;
        }

        return totalPenalty;
    }

    private static void CheckMovingSegmentAgainstArrowOBB(
        ArrowThreat a,
        Vector2 curPos,
        Vector2 playerVel,
        float segEnd,
        float hitClear,
        float camMinX,
        float camMaxX,
        float camMinY,
        float camMaxY,
        ref float worstDMin,
        ref float worstT)
    {
        // CRITICAL: start moving-segment checks at tMin (~0.08s), NOT t=0!
        // Sampling t=0 at curPos gave EVERY moving candidate the exact same t=0 overlap penalty as standing still,
        // causing moving-away candidates to lose to standing still (curPos) in dense bullet storms!
        float tMin = Mathf.Min(0.08f, segEnd);

        // Analytically find CPA of centers, plus check endpoints (crucial for wide OBBs where closest edge != center CPA!)
        Vector2 dp = a.Pos - curPos;
        Vector2 dv = a.Vel - playerVel;
        float dvSq = dv.sqrMagnitude;
        float tCpa = dvSq > 1e-4f
            ? Mathf.Clamp(-Vector2.Dot(dp, dv) / dvSq, tMin, segEnd)
            : tMin;

        // Also check the time when Y (or along-vel) aligns with the wide box!
        float tAlign = -1f;
        if (a.HalfW > a.HalfH * 1.5f || a.HalfH > a.HalfW * 1.5f)
        {
            // Project onto thin axis (the axis perpendicular to the wide face)
            Vector2 thinAxis = a.HalfW >= a.HalfH ? a.Up : a.Right;
            float denom = Vector2.Dot(dv, thinAxis);
            if (Mathf.Abs(denom) > 1e-3f)
            {
                float tA = -Vector2.Dot(dp, thinAxis) / denom;
                if (tA >= tMin && tA < segEnd)
                {
                    tAlign = tA;
                }
            }
        }

        SampleOBBAtTime(a, curPos + playerVel * tMin, tMin, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        if (Mathf.Abs(tCpa - tMin) > 0.01f)
        {
            SampleOBBAtTime(a, curPos + playerVel * tCpa, tCpa, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
        if (tAlign > 0f)
        {
            SampleOBBAtTime(a, curPos + playerVel * tAlign, tAlign, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
        if (segEnd > 0.08f)
        {
            float tMid = segEnd * 0.5f;
            SampleOBBAtTime(a, curPos + playerVel * tMid, tMid, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
        // Check end of moving segment if it could clip
        if (segEnd > 0.05f && Mathf.Abs(segEnd - tCpa) > 0.05f)
        {
            SampleOBBAtTime(a, curPos + playerVel * segEnd, segEnd, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
    }

    private static void CheckHoldAgainstArrowOBB(
        ArrowThreat a,
        Vector2 holdPos,
        float tStart,
        float tEnd,
        float hitClear,
        float camMinX,
        float camMaxX,
        float camMinY,
        float camMaxY,
        ref float worstDMin,
        ref float worstT)
    {
        Vector2 bStart = PredictArrowPos(a, tStart, camMinX, camMaxX, camMinY, camMaxY);
        Vector2 dp = bStart - holdPos;
        Vector2 dv = a.Vel;
        float dvSq = dv.sqrMagnitude;
        float remDur = tEnd - tStart;

        float dtCpa = dvSq > 1e-4f
            ? Mathf.Clamp(-Vector2.Dot(dp, dv) / dvSq, 0f, remDur)
            : 0f;

        // Also check exact time when a wide shield's thin face sweeps across holdPos!
        float tAlign = -1f;
        if (a.HalfW > a.HalfH * 1.5f || a.HalfH > a.HalfW * 1.5f)
        {
            Vector2 thinAxis = a.HalfW >= a.HalfH ? a.Up : a.Right;
            float denom = Vector2.Dot(dv, thinAxis);
            if (Mathf.Abs(denom) > 1e-3f)
            {
                float dtA = -Vector2.Dot(dp, thinAxis) / denom;
                if (dtA >= 0f && dtA <= remDur)
                {
                    tAlign = tStart + dtA;
                }
            }
        }

        // Ignore if arrow is already past holdPos at tStart and clear
        float tCpa = tStart + dtCpa;
        if (dtCpa > 0.001f || Vector2.Dot(dp, dv) < 0f || DistanceToOBB(holdPos, bStart, a.Right, a.Up, a.HalfW, a.HalfH) <= hitClear)
        {
            SampleOBBAtTime(a, holdPos, tCpa, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
        if (tAlign >= 0f)
        {
            SampleOBBAtTime(a, holdPos, tAlign, camMinX, camMaxX, camMinY, camMaxY, ref worstDMin, ref worstT);
        }
    }

    private static void SampleOBBAtTime(
        ArrowThreat a,
        Vector2 playerPos,
        float t,
        float camMinX,
        float camMaxX,
        float camMinY,
        float camMaxY,
        ref float worstDMin,
        ref float worstT)
    {
        Vector2 bPos = PredictArrowPos(a, t, camMinX, camMaxX, camMinY, camMaxY);
        float d = DistanceToOBB(playerPos, bPos, a.Right, a.Up, a.HalfW, a.HalfH);
        if (d < worstDMin)
        {
            worstDMin = d;
            worstT = t;
        }
    }

    private static Vector2 PredictArrowPos(ArrowThreat a, float t, float camMinX, float camMaxX, float camMinY, float camMaxY)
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
        if (a.BouncesX)
        {
            if (p.x < camMinX)
            {
                p.x = camMinX + (camMinX - p.x);
            }
            else if (p.x > camMaxX)
            {
                p.x = camMaxX - (p.x - camMaxX);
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
            float dy = ePos.y - pos.y;
            float distSq = dx * dx + dy * dy;

            if (distSq < safeCircleR * safeCircleR)
            {
                float dist = Mathf.Sqrt(distSq);
                if (dist < punchR + 0.15f)
                {
                    float depth = 1f - (dist / (punchR + 0.15f));
                    penalty += 2600f + 1600f * depth;
                }
                else
                {
                    float depth = 1f - ((dist - (punchR + 0.15f)) / (safeCircleR - (punchR + 0.15f)));
                    penalty += 900f * depth + 180f;
                }
            }
            else if (dy > 0.25f)
            {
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

    private static void CollectSafePickups(Vector2 curPos, float minX, float maxX, float minY, float maxY)
    {
        _safePickupCount = 0;
        if (PoolMgr.I == null || PoolMgr.I.PickupPool == null)
        {
            return;
        }

        float hpRatio = 1f;
        float pullRange = 1.0f;
        if (BattleSaveData.I != null && UpgradeMgr.I != null)
        {
            if (UpgradeMgr.I.MaxHealth > 0)
            {
                hpRatio = BattleSaveData.I.CurHealth / (float)UpgradeMgr.I.MaxHealth;
            }
            pullRange = Mathf.Max(0.8f, UpgradeMgr.I.PickupRange);
        }

        // Compute dynamic frontline ceiling from lowest active enemy so pickup/pickupFallback never drags AI
        // up into descending waves where low shooting speed (2.8 tiles/s) cannot retreat in time.
        float frontEnemyY = maxY + 10f;
        var activePieces = BattleSaveData.I != null ? BattleSaveData.I.Pieces : null;
        if (activePieces != null)
        {
            for (int i = 0; i < activePieces.Count; i++)
            {
                var inst = activePieces[i];
                if (IsHarmlessPiece(inst)) continue;
                float ey = inst.Obj.transform.position.y;
                if (ey < frontEnemyY) frontEnemyY = ey;
            }
        }
        float normalPickupCeilingY = Mathf.Max(minY + 1.2f, frontEnemyY - 2.6f);
        float urgentPickupCeilingY = Mathf.Max(minY + 1.5f, frontEnemyY - 1.6f);

        // Scan 100% of PickupPool (NEVER return early when buffer fills!)
        // If > MaxSafePickups exist on screen, keep the highest-priority / closest ones so lower-arena gems are NEVER dropped.
        var pools = PoolMgr.I.PickupPool;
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
                PickupObj obj = pool[i];
                if (obj == null || !obj.gameObject.activeInHierarchy || obj.CurState != PickupObjState.kIdle || obj.Inst == null)
                {
                    continue;
                }

                Vector2 pos = obj.transform.position;
                // Allow pickups slightly below minY / outside side walls if still within PickupRange!
                if (pos.y < minY - pullRange || pos.y > maxY + pullRange * 0.5f
                    || pos.x < minX - pullRange || pos.x > maxX + pullRange)
                {
                    continue;
                }

                float baseVal = 0f;
                bool isUrgent = false;
                bool isXp = false;

                switch (obj.Inst.Type)
                {
                    case PickupType.kFuser:
                        baseVal = 120f;
                        isUrgent = true;
                        break;
                    case PickupType.kHealth:
                        if (hpRatio >= 0.98f) continue;
                        if (hpRatio < 0.55f)
                        {
                            baseVal = 110f + (0.55f - hpRatio) * 120f;
                            isUrgent = true;
                        }
                        else
                        {
                            baseVal = 36f;
                        }
                        break;
                    case PickupType.kMagnet:
                        baseVal = 95f;
                        isUrgent = true;
                        break;
                    case PickupType.kBlueprint:
                    case PickupType.kEgg:
                    case PickupType.kGear:
                    case PickupType.kGearDLC:
                        baseVal = 85f;
                        isUrgent = true;
                        break;
                    case PickupType.kGemBag:
                    case PickupType.kRainbowGem:
                        baseVal = 48f;
                        isXp = true;
                        break;
                    case PickupType.kXP4:
                        baseVal = 38f;
                        isXp = true;
                        break;
                    case PickupType.kXP3:
                        baseVal = 32f;
                        isXp = true;
                        break;
                    case PickupType.kGoldBagSmall:
                        baseVal = 28f;
                        break;
                    case PickupType.kWheat:
                    case PickupType.kWood:
                    case PickupType.kStone:
                        baseVal = 24f;
                        break;
                    case PickupType.kXP2:
                        baseVal = 22f;
                        isXp = true;
                        break;
                    case PickupType.kGold:
                        baseVal = 18f;
                        break;
                    case PickupType.kXP:
                        baseVal = 15f;
                        isXp = true;
                        break;
                    case PickupType.kGoldSmall:
                        baseVal = 12f;
                        break;
                    default:
                        continue;
                }

                Vector2 targetPos = ClampToArena(pos, minX, maxX, minY, maxY);
                float maxAllowedY = isUrgent ? urgentPickupCeilingY : normalPickupCeilingY;
                if (targetPos.y > maxAllowedY || EvaluateEnemyDanger(targetPos) >= 5f)
                {
                    // Gem is too high near enemy frontline or inside a punch zone: try finding a safe standoff point
                    // within PickupRange (magnet radius) below the ceiling so we can pull it safely without getting punched!
                    if (!TryFindPickupStandoff(pos, pullRange, minX, maxX, minY, Mathf.Min(maxY, maxAllowedY), out targetPos))
                    {
                        continue;
                    }
                }

                var entry = new SafePickup
                {
                    Pos = targetPos,
                    BaseValue = baseVal,
                    IsUrgent = isUrgent,
                    IsXp = isXp
                };

                if (_safePickupCount < MaxSafePickups)
                {
                    SafePickups[_safePickupCount++] = entry;
                }
                else
                {
                    // Replace the weakest/farthest entry if this pickup is better
                    float newRank = baseVal - Vector2.Distance(curPos, targetPos) * 1.15f + (isUrgent ? 200f : 0f);
                    int worstIdx = -1;
                    float worstRank = newRank;
                    for (int k = 0; k < _safePickupCount; k++)
                    {
                        SafePickup ex = SafePickups[k];
                        float exRank = ex.BaseValue - Vector2.Distance(curPos, ex.Pos) * 1.15f + (ex.IsUrgent ? 200f : 0f);
                        if (exRank < worstRank)
                        {
                            worstRank = exRank;
                            worstIdx = k;
                        }
                    }
                    if (worstIdx >= 0)
                    {
                        SafePickups[worstIdx] = entry;
                    }
                }
            }
        }
    }

    private static bool TryFindPickupStandoff(
        Vector2 gemPos,
        float pullRange,
        float minX,
        float maxX,
        float minY,
        float maxY,
        out Vector2 safeStandPos)
    {
        safeStandPos = gemPos;
        float r = pullRange - 0.22f;
        if (r < 0.45f)
        {
            return false;
        }

        // Prefer standing below or to the sides of the gem (away from descending enemies)
        Vector2[] dirs =
        {
            new Vector2(0f, -1f),
            new Vector2(-0.707f, -0.707f),
            new Vector2(0.707f, -0.707f),
            new Vector2(-1f, 0f),
            new Vector2(1f, 0f),
            new Vector2(-0.707f, 0.707f),
            new Vector2(0.707f, 0.707f),
            new Vector2(0f, 1f)
        };

        float bestDanger = 5f;
        bool found = false;
        for (int i = 0; i < dirs.Length; i++)
        {
            Vector2 cand = ClampToArena(gemPos + dirs[i] * r, minX, maxX, minY, maxY);
            // Verify the clamped standoff point is still actually inside PickupRange of the gem
            if (Vector2.Distance(cand, gemPos) > pullRange - 0.12f)
            {
                continue;
            }
            float danger = EvaluateEnemyDanger(cand);
            if (danger < bestDanger)
            {
                bestDanger = danger;
                safeStandPos = cand;
                found = true;
                if (danger < 0.5f)
                {
                    return true;
                }
            }
        }

        return found;
    }

    private static bool TryFindBestSafePickup(
        Vector2 curPos,
        out Vector2 bestPos,
        out float bestPriority,
        out bool isUrgent)
    {
        bestPos = curPos;
        bestPriority = float.NegativeInfinity;
        isUrgent = false;

        if (_safePickupCount == 0)
        {
            return false;
        }

        bool found = false;
        for (int i = 0; i < _safePickupCount; i++)
        {
            SafePickup sp = SafePickups[i];
            float dist = Vector2.Distance(curPos, sp.Pos);
            if (!sp.IsUrgent && dist > 12.0f)
            {
                continue;
            }

            float clusterBonus = 0f;
            if (sp.IsXp)
            {
                for (int j = 0; j < _safePickupCount; j++)
                {
                    if (i == j) continue;
                    if ((SafePickups[j].Pos - sp.Pos).sqrMagnitude <= 5.76f) // 2.4^2
                    {
                        clusterBonus += SafePickups[j].IsXp ? 3.5f : 2.0f;
                        if (clusterBonus >= 25f)
                        {
                            clusterBonus = 25f;
                            break;
                        }
                    }
                }
            }

            // Gentle distance decay so even single kXP gems across the lower arena stay positive (> 0)
            // and never get silently dropped just because they are 2+ units away.
            float distPenalty = sp.IsUrgent ? (dist * 1.4f) : (dist * 1.15f);
            float score = sp.BaseValue + clusterBonus - distPenalty;
            if (score > bestPriority)
            {
                bestPriority = score;
                bestPos = sp.Pos;
                isUrgent = sp.IsUrgent;
                found = true;
            }
        }

        return found && bestPriority > 0f;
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
        // Always refresh safe pickups quickly (used both for tactical goal and opportunistic dodge)
        CollectSafePickups(curPos, minX, maxX, minY, maxY);

        // Invalidate cache early if we already arrived at the previous tactical goal (e.g. just picked up a gem)
        if (_hasTacticalGoal
            && (now - _lastTacticalEvalTime) < TacticalReevalInterval
            && (_tacticalGoal - curPos).sqrMagnitude > 0.42f)
        {
            return _tacticalGoal;
        }

        _lastTacticalEvalTime = now;
        float volleyDmg = RadicalBrain.EstimateVolleyDamage();

        FindApproachingThreats(curPos, attackY, volleyDmg, out GridPieceInst killableThreat, out GridPieceInst skippedTank);
        bool hasPickup = TryFindBestSafePickup(curPos, out Vector2 pickupPos, out float pickupPriority, out bool isUrgentPickup);

        // 1. Urgent pickups (Fuser, Magnet, low-HP Health, Blueprint/Egg) always take top tactical priority!
        if (hasPickup && isUrgentPickup)
        {
            _tacticalGoal = pickupPos;
            _hasTacticalGoal = true;
            _lastGoalKind = "urgentPickup";
            return pickupPos;
        }

        // 2. Sweep safe gems/pickups freely when no enemy is pressuring the lower arena.
        //    If a killable threat / Boss is actively closing in (<= attackY + 5.2f), intercept it first
        //    so fast ball-return melts it before it can overrun into melee range (only grabbing gems right next to us <= 3.0u).
        if (hasPickup)
        {
            bool enemyPressuring = killableThreat != null
                && killableThreat.Obj != null
                && killableThreat.Obj.transform.position.y <= attackY + 5.2f
                && Vector2.Distance(curPos, pickupPos) > 3.0f;
            if (!enemyPressuring)
            {
                _tacticalGoal = pickupPos;
                _hasTacticalGoal = true;
                _lastGoalKind = "pickup";
                return pickupPos;
            }
        }

        // 3. Direct intercept of killable threat / Boss
        if (killableThreat != null && killableThreat.Obj != null)
        {
            Vector2 ePos = killableThreat.Obj.transform.position;
            float punchR = GetEnemyPunchRadius(killableThreat);
            bool isBoss = killableThreat.Type.IsBoss();
            if (TryFindDirectIntercept(curPos, ePos, punchR, isBoss, minX, maxX, minY, maxY, out Vector2 interceptPos))
            {
                _tacticalGoal = interceptPos;
                _hasTacticalGoal = true;
                _lastGoalKind = isBoss ? "bossIntercept" : "intercept";
                return interceptPos;
            }
        }

        // 4. Normal nearby safe pickup (from our smart scanner, with vanilla origTgtPos as fallback)
        if (hasPickup)
        {
            _tacticalGoal = pickupPos;
            _hasTacticalGoal = true;
            _lastGoalKind = "pickupFallback";
            return pickupPos;
        }

        if ((origTgtPos - curPos).sqrMagnitude > 0.35f && Vector2.Distance(curPos, origTgtPos) < 6.0f)
        {
            Vector2 clampedOrig = ClampToArena(origTgtPos, minX, maxX, minY, maxY);
            if (EvaluateEnemyDanger(clampedOrig) < 10f)
            {
                _tacticalGoal = clampedOrig;
                _hasTacticalGoal = true;
                _lastGoalKind = "origPickup";
                return clampedOrig;
            }
        }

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

        // Keep default combat bands comfortably ABOVE the bottom wall (minY + 1.6f) so we always have room to maneuver
        float[] yBands =
        {
            Mathf.Clamp(minY + 1.6f, minY, maxY),
            Mathf.Clamp(attackY + 2.0f, minY, maxY),
            Mathf.Clamp(attackY + 3.8f, minY, maxY)
        };
        const int xSamples = 5;
        for (int iy = 0; iy < yBands.Length; iy++)
        {
            for (int ix = 0; ix < xSamples; ix++)
            {
                float tx = (float)ix / (xSamples - 1);
                float cx = Mathf.Lerp(minX + 0.65f, maxX - 0.65f, tx);
                Vector2 cand = new Vector2(cx, yBands[iy]);
                EvaluateVantageCandidate(curPos, cand, volleyDmg, skippedTank, ref bestPos, ref bestScore);
            }
        }

        _tacticalGoal = bestPos;
        _hasTacticalGoal = true;
        _lastGoalKind = skippedTank != null ? "flankTank" : "vantage";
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
        float safeY1 = -(punchR + EnemyPunchExtraOverhead + (isBoss ? 0.65f : 0.30f));
        float safeY2 = safeY1 - 0.9f;
        float[] dxOffsets = { 0f, -1.3f, 1.3f, -2.6f, 2.6f };
        float[] dyOffsets = { safeY1, safeY2 };

        for (int iy = 0; iy < dyOffsets.Length; iy++)
        {
            // Avoid pinning intercept right on the bottom border unless forced
            float cy = Mathf.Clamp(ePos.y + dyOffsets[iy], Mathf.Min(maxY, minY + 1.2f), maxY);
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
