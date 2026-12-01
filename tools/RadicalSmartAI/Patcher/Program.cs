using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string ManagedDir = "/Users/vtit/Library/Application Support/Steam/steamapps/common/BALLxPIT/Balls.app/Contents/Resources/Data/Managed";
string assemblyPath = Path.Combine(ManagedDir, "Assembly-CSharp.dll");
string backupPath = Path.Combine(ManagedDir, "Assembly-CSharp.dll.bak");
string installedAiDll = Path.Combine(ManagedDir, "SmartRadicalAI.dll");
string installedTiersIni = Path.Combine(ManagedDir, "RadicalItemTiers.ini");

if (args.Length == 0 || (args[0] != "--apply" && args[0] != "--restore" && args[0] != "--status" && args[0] != "--inspect"))
{
    Console.WriteLine("Usage: Patcher --apply <path-to-SmartRadicalAI.dll> [path-to-RadicalItemTiers.ini] | --restore | --status | --inspect <TypeName>");
    return 1;
}

if (args[0] == "--inspect")
{
    string targetType = args.Length >= 2 ? args[1] : "CharInfo";
    var r = new DefaultAssemblyResolver();
    r.AddSearchDirectory(ManagedDir);
    using var asm = AssemblyDefinition.ReadAssembly(File.Exists(backupPath) ? backupPath : assemblyPath, new ReaderParameters { AssemblyResolver = r });
    if (targetType.StartsWith("enum:", StringComparison.OrdinalIgnoreCase))
    {
        var t = asm.MainModule.GetType(targetType.Substring(5));
        if (t != null)
        {
            foreach (var f in t.Fields.Where(x => x.IsStatic && x.HasConstant))
                Console.WriteLine($"{f.Constant}: {f.Name}");
        }
        return 0;
    }
    if (targetType.StartsWith("il:", StringComparison.OrdinalIgnoreCase))
    {
        var parts = targetType.Substring(3).Split('.');
        string typeName = string.Join(".", parts.Take(parts.Length - 1));
        string methodName = parts[^1];
        var t = asm.MainModule.GetType(typeName);
        if (t != null)
        {
            foreach (var m in t.Methods.Where(x => x.Name == methodName && x.HasBody))
            {
                Console.WriteLine($"=== {m.FullName} ===");
                foreach (var ins in m.Body.Instructions) Console.WriteLine($"  {ins}");
            }
            foreach (var nt in t.NestedTypes.Where(x => x.Name.Contains(methodName, StringComparison.OrdinalIgnoreCase)))
            {
                var mn = nt.Methods.FirstOrDefault(x => x.Name == "MoveNext" && x.HasBody);
                if (mn != null)
                {
                    Console.WriteLine($"=== {nt.FullName}.MoveNext ===");
                    foreach (var ins in mn.Body.Instructions) Console.WriteLine($"  {ins}");
                }
            }
        }
        return 0;
    }
    if (targetType.StartsWith("method:", StringComparison.OrdinalIgnoreCase))
    {
        string mQuery = targetType.Substring(7);
        foreach (var t in asm.MainModule.Types)
        {
            foreach (var m in t.Methods)
            {
                if (m.Name.Contains(mQuery, StringComparison.OrdinalIgnoreCase))
                {
                    var ps = string.Join(", ", m.Parameters.Select(p => $"{p.ParameterType.Name} {p.Name}"));
                    Console.WriteLine($"{t.FullName}.{m.Name}({ps}) -> {m.ReturnType.Name}");
                }
            }
        }
        return 0;
    }
    foreach (var t in asm.MainModule.Types.Where(t => t.Name.Contains(targetType, StringComparison.OrdinalIgnoreCase)))
    {
        Console.WriteLine($"TYPE {t.FullName} : {t.BaseType?.FullName}");
        foreach (var m in t.Methods)
        {
            if (m.Name.Contains("Name", StringComparison.OrdinalIgnoreCase) || t.Name.Equals(targetType, StringComparison.OrdinalIgnoreCase))
            {
                var ps = string.Join(", ", m.Parameters.Select(p => $"{p.ParameterType.Name} {p.Name}"));
                Console.WriteLine($"  {m.ReturnType.Name} {m.Name}({ps})");
            }
        }
    }
    return 0;
}

if (args[0] == "--status")
{
    Console.WriteLine($"Backup exists:          {File.Exists(backupPath)}");
    Console.WriteLine($"SmartRadicalAI.dll:     {File.Exists(installedAiDll)}");
    Console.WriteLine($"RadicalItemTiers.ini:   {File.Exists(installedTiersIni)}");
    return 0;
}

if (IsGameRunning())
{
    Console.Error.WriteLine("ERROR: BALL x PIT is currently running. Close the game before patching/restoring.");
    return 1;
}

if (args[0] == "--restore")
{
    if (!File.Exists(backupPath))
    {
        Console.Error.WriteLine($"ERROR: Backup not found at {backupPath}");
        return 1;
    }
    File.Copy(backupPath, assemblyPath, overwrite: true);
    if (File.Exists(installedAiDll)) File.Delete(installedAiDll);
    if (File.Exists(installedTiersIni)) File.Delete(installedTiersIni);
    Console.WriteLine("Restored original Assembly-CSharp.dll and removed SmartRadicalAI files.");
    return 0;
}

// --apply
if (args.Length < 2 || !File.Exists(args[1]))
{
    Console.Error.WriteLine("ERROR: Provide path to built SmartRadicalAI.dll");
    return 1;
}
string builtAiDll = Path.GetFullPath(args[1]);
string? tiersIniSource = args.Length >= 3 && File.Exists(args[2]) ? Path.GetFullPath(args[2]) : null;

if (!File.Exists(backupPath))
{
    File.Copy(assemblyPath, backupPath, overwrite: false);
    Console.WriteLine($"Created backup: {backupPath}");
}

File.Copy(builtAiDll, installedAiDll, overwrite: true);
Console.WriteLine($"Copied {installedAiDll}");

if (tiersIniSource != null)
{
    File.Copy(tiersIniSource, installedTiersIni, overwrite: true);
    Console.WriteLine($"Copied {installedTiersIni}");
}

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(ManagedDir);

using var aiAsm = AssemblyDefinition.ReadAssembly(installedAiDll, new ReaderParameters { AssemblyResolver = resolver });

// ABI guard: verify every method/field referenced by SmartRadicalAI.dll resolves against Managed/
// (catches Unity-stripped mscorlib/UnityEngine APIs like File.ReadAllLines before launch!)
var unresolvedRefs = new List<string>();
foreach (var t in aiAsm.MainModule.Types)
{
    foreach (var m in t.Methods)
    {
        if (!m.HasBody) continue;
        foreach (var ins in m.Body.Instructions)
        {
            if (ins.Operand is MethodReference mr && mr.Resolve() == null)
            {
                unresolvedRefs.Add($"{t.Name}.{m.Name} -> METHOD {mr.FullName}");
            }
            else if (ins.Operand is FieldReference fr && fr.Resolve() == null)
            {
                unresolvedRefs.Add($"{t.Name}.{m.Name} -> FIELD {fr.FullName}");
            }
        }
    }
}
if (unresolvedRefs.Count > 0)
{
    throw new InvalidOperationException(
        $"SmartRadicalAI.dll references {unresolvedRefs.Count} stripped/missing member(s) in Managed/:\n  " +
        string.Join("\n  ", unresolvedRefs.Distinct()));
}
Console.WriteLine("ABI check passed: 0 unresolved method/field references in SmartRadicalAI.dll");

var brainType = aiAsm.MainModule.GetType("SmartRadicalAI.RadicalBrain")
    ?? throw new InvalidOperationException("SmartRadicalAI.RadicalBrain not found");
var brainPickMethod = brainType.Methods.First(m => m.Name == "PickBestAimDir" && m.Parameters.Count == 3);

var pickerType = aiAsm.MainModule.GetType("SmartRadicalAI.ItemPicker")
    ?? throw new InvalidOperationException("SmartRadicalAI.ItemPicker not found");
var itemPickMethod = pickerType.Methods.First(m => m.Name == "ChooseBestUpgradeIndex" && m.Parameters.Count == 2);
var chooseEvoBtnMethod = pickerType.Methods.First(m => m.Name == "ChooseBestEvoBtn" && m.Parameters.Count == 1);
var scoreHeroComboMethod = pickerType.Methods.First(m => m.Name == "ScoreHeroCombo" && m.Parameters.Count == 3);

var namePatchType = aiAsm.MainModule.GetType("SmartRadicalAI.RadicalNamePatch")
    ?? throw new InvalidOperationException("SmartRadicalAI.RadicalNamePatch not found");
var namePatchMethod = namePatchType.Methods.First(m => m.Name == "PatchTranslation" && m.Parameters.Count == 2);

var moveBrainType = aiAsm.MainModule.GetType("SmartRadicalAI.MoveBrain")
    ?? throw new InvalidOperationException("SmartRadicalAI.MoveBrain not found");
var moveAdjustMethod = moveBrainType.Methods.First(m => m.Name == "AdjustTargetPos" && m.Parameters.Count == 2);
var registerCannonballMethod = moveBrainType.Methods.First(m => m.Name == "RegisterCannonball" && m.Parameters.Count == 3);
var registerLaserMethod = moveBrainType.Methods.First(m => m.Name == "RegisterLaser" && m.Parameters.Count == 4);
var onDamagedMethod = moveBrainType.Methods.First(m => m.Name == "OnPlayerDamaged" && m.Parameters.Count == 3);

// Always read from the untouched backup so patching is cleanly idempotent
string tempOut = assemblyPath + ".patched.tmp";
using (var gameAsm = AssemblyDefinition.ReadAssembly(backupPath, new ReaderParameters { AssemblyResolver = resolver }))
{
    // Patch 1: BallUtl.PickBestAimDir -> SmartRadicalAI.RadicalBrain.PickBestAimDir
    var ballUtl = gameAsm.MainModule.GetType("BallUtl")
        ?? throw new InvalidOperationException("BallUtl type not found");
    var aimTarget = ballUtl.Methods.First(m => m.Name == "PickBestAimDir" && m.Parameters.Count == 3);
    var importedBrainPick = gameAsm.MainModule.ImportReference(brainPickMethod);

    aimTarget.Body.Variables.Clear();
    aimTarget.Body.ExceptionHandlers.Clear();
    var aimIl = aimTarget.Body.GetILProcessor();
    aimTarget.Body.Instructions.Clear();
    aimIl.Append(aimIl.Create(OpCodes.Ldarg_0));
    aimIl.Append(aimIl.Create(OpCodes.Ldarg_1));
    aimIl.Append(aimIl.Create(OpCodes.Ldarg_2));
    aimIl.Append(aimIl.Create(OpCodes.Call, importedBrainPick));
    aimIl.Append(aimIl.Create(OpCodes.Ret));
    Console.WriteLine("Patched BallUtl.PickBestAimDir -> RadicalBrain.PickBestAimDir");

    // Patch 2: LevelUpUI.<_RunAutopicker>d__*.MoveNext -> override bestIdx via ItemPicker.ChooseBestUpgradeIndex
    var levelUpUi = gameAsm.MainModule.GetType("LevelUpUI")
        ?? throw new InvalidOperationException("LevelUpUI type not found");
    var autopickerState = levelUpUi.NestedTypes.FirstOrDefault(t => t.Name.Contains("_RunAutopicker"))
        ?? throw new InvalidOperationException("LevelUpUI._RunAutopicker state machine not found");
    var moveNext = autopickerState.Methods.First(m => m.Name == "MoveNext");
    var thisField = autopickerState.Fields.First(f => f.Name.Contains("4__this"));
    var bestIdxField = autopickerState.Fields.First(f => f.Name.Contains("bestIdx"));
    var importedItemPick = gameAsm.MainModule.ImportReference(itemPickMethod);

    // Find: call LevelUpUI::HoverBtn(LevelUpBtn) and locate the start of its call sequence
    // Pattern in IL before HoverBtn:
    //   ldloc.X (or ldarg.0 + ldfld <>4__this)   <-- receiver for HoverBtn
    //   ldloc.X (or ldarg.0 + ldfld <>4__this)   <-- receiver for Btns
    //   ldfld LevelUpUI::Btns
    //   ldarg.0
    //   ldfld <bestIdx>5__*
    //   ldelem.ref
    //   call LevelUpUI::HoverBtn
    var instrs = moveNext.Body.Instructions;
    int hoverIdx = -1;
    for (int i = 0; i < instrs.Count; i++)
    {
        if ((instrs[i].OpCode == OpCodes.Call || instrs[i].OpCode == OpCodes.Callvirt)
            && instrs[i].Operand is MethodReference mr
            && mr.Name == "HoverBtn")
        {
            hoverIdx = i;
            break;
        }
    }
    if (hoverIdx < 6)
    {
        throw new InvalidOperationException("Could not locate HoverBtn call inside _RunAutopicker.MoveNext");
    }

    // Walk back to the first instruction that loads LevelUpUI for HoverBtn:
    // Find ldfld Btns before hoverIdx, then go back 2 instructions (receiver for Btns + receiver for HoverBtn)
    int btnsLoadIdx = -1;
    for (int i = hoverIdx - 1; i >= Math.Max(0, hoverIdx - 8); i--)
    {
        if (instrs[i].OpCode == OpCodes.Ldfld && instrs[i].Operand is FieldReference fr && fr.Name == "Btns")
        {
            btnsLoadIdx = i;
            break;
        }
    }
    if (btnsLoadIdx < 2)
    {
        throw new InvalidOperationException("Could not locate Btns load before HoverBtn");
    }

    // Anchor at the instruction right before loading HoverBtn's receiver (btnsLoadIdx - 2 if ldloc, or check)
    int anchorIdx = btnsLoadIdx - 2;
    var anchor = instrs[anchorIdx];
    var origOp = anchor.OpCode;
    var origOperand = anchor.Operand;

    // Replace anchor in-place with Nop so ALL existing branch targets pointing to anchor remain valid,
    // then insert our bestIdx override, then re-emit the original instruction.
    anchor.OpCode = OpCodes.Nop;
    anchor.Operand = null;

    var il = moveNext.Body.GetILProcessor();
    var cursor = anchor;

    void EmitAfter(Instruction next)
    {
        il.InsertAfter(cursor, next);
        cursor = next;
    }

    // this.<bestIdx> = ItemPicker.ChooseBestUpgradeIndex(this.<>4__this, this.<bestIdx>);
    EmitAfter(il.Create(OpCodes.Ldarg_0));
    EmitAfter(il.Create(OpCodes.Ldarg_0));
    EmitAfter(il.Create(OpCodes.Ldfld, thisField));
    EmitAfter(il.Create(OpCodes.Ldarg_0));
    EmitAfter(il.Create(OpCodes.Ldfld, bestIdxField));
    EmitAfter(il.Create(OpCodes.Call, importedItemPick));
    EmitAfter(il.Create(OpCodes.Stfld, bestIdxField));

    // Re-emit original anchor instruction
    EmitAfter(origOperand != null ? Instruction.Create(origOp, origOperand as dynamic) : il.Create(origOp));

    Console.WriteLine($"Patched {autopickerState.Name}.MoveNext -> ItemPicker.ChooseBestUpgradeIndex");

    // Patch 8: LevelUpUI.<_RunAutopicker>d__*.MoveNext (kGotFuser -> SelectEvo)
    // Replace `ldfld EvoSelectBtns; ldc.i4.0; ldelem.ref` right before `call SelectEvo`
    // with `call ItemPicker.ChooseBestEvoBtn(LevelUpUI); nop; nop;` (preserving all branch targets!)
    var importedChooseEvoBtn = gameAsm.MainModule.ImportReference(chooseEvoBtnMethod);
    int selectEvoIdx = -1;
    for (int i = 3; i < instrs.Count; i++)
    {
        if ((instrs[i].OpCode == OpCodes.Call || instrs[i].OpCode == OpCodes.Callvirt)
            && instrs[i].Operand is MethodReference mr
            && mr.Name == "SelectEvo"
            && instrs[i - 1].OpCode == OpCodes.Ldelem_Ref
            && instrs[i - 2].OpCode == OpCodes.Ldc_I4_0
            && instrs[i - 3].OpCode == OpCodes.Ldfld
            && instrs[i - 3].Operand is FieldReference fr
            && fr.Name == "EvoSelectBtns")
        {
            selectEvoIdx = i;
            break;
        }
    }
    if (selectEvoIdx < 3)
    {
        throw new InvalidOperationException("Could not locate EvoSelectBtns[0] -> SelectEvo pattern inside _RunAutopicker.MoveNext");
    }
    instrs[selectEvoIdx - 3].OpCode = OpCodes.Call;
    instrs[selectEvoIdx - 3].Operand = importedChooseEvoBtn;
    instrs[selectEvoIdx - 2].OpCode = OpCodes.Nop;
    instrs[selectEvoIdx - 2].Operand = null;
    instrs[selectEvoIdx - 1].OpCode = OpCodes.Nop;
    instrs[selectEvoIdx - 1].Operand = null;
    Console.WriteLine($"Patched {autopickerState.Name}.MoveNext (kGotFuser SelectEvo) -> ItemPicker.ChooseBestEvoBtn");

    // Patch 9: LevelUpUI.GetComboScore(int, HeroCombo) -> ItemPicker.ScoreHeroCombo
    var getComboScore = levelUpUi.Methods.First(m => m.Name == "GetComboScore" && m.Parameters.Count == 2);
    var importedScoreCombo = gameAsm.MainModule.ImportReference(scoreHeroComboMethod);
    getComboScore.Body.Variables.Clear();
    getComboScore.Body.ExceptionHandlers.Clear();
    var comboIl = getComboScore.Body.GetILProcessor();
    getComboScore.Body.Instructions.Clear();
    comboIl.Append(comboIl.Create(OpCodes.Ldarg_0));
    comboIl.Append(comboIl.Create(OpCodes.Ldarg_1));
    comboIl.Append(comboIl.Create(OpCodes.Ldarg_2));
    comboIl.Append(comboIl.Create(OpCodes.Call, importedScoreCombo));
    comboIl.Append(comboIl.Create(OpCodes.Ret));
    Console.WriteLine("Patched LevelUpUI.GetComboScore -> ItemPicker.ScoreHeroCombo");

    // Patch 3: I2.Loc.LocalizationManager.TryGetTranslation -> append " Custom" to Radical's display name
    var locMgr = gameAsm.MainModule.GetType("I2.Loc.LocalizationManager")
        ?? throw new InvalidOperationException("I2.Loc.LocalizationManager not found");
    var tryGetTrans = locMgr.Methods.First(m => m.Name == "TryGetTranslation" && m.Parameters.Count == 9);
    var importedNamePatch = gameAsm.MainModule.ImportReference(namePatchMethod);

    var locInstrs = tryGetTrans.Body.Instructions;
    Instruction? retTrueAnchor = null;
    for (int i = 0; i < locInstrs.Count - 1; i++)
    {
        if (locInstrs[i].OpCode == OpCodes.Ldc_I4_1 && locInstrs[i + 1].OpCode == OpCodes.Ret)
        {
            retTrueAnchor = locInstrs[i];
            break;
        }
    }
    if (retTrueAnchor == null)
    {
        throw new InvalidOperationException("Could not locate 'return true' inside LocalizationManager.TryGetTranslation");
    }

    // Preserve any branch target pointing to retTrueAnchor by replacing it with Nop in-place
    retTrueAnchor.OpCode = OpCodes.Nop;
    retTrueAnchor.Operand = null;

    var locIl = tryGetTrans.Body.GetILProcessor();
    var locCursor = retTrueAnchor;
    void EmitLocAfter(Instruction next)
    {
        locIl.InsertAfter(locCursor, next);
        locCursor = next;
    }

    EmitLocAfter(locIl.Create(OpCodes.Ldarg_0));
    EmitLocAfter(locIl.Create(OpCodes.Ldarg_1));
    EmitLocAfter(locIl.Create(OpCodes.Call, importedNamePatch));
    EmitLocAfter(locIl.Create(OpCodes.Ldc_I4_1));
    Console.WriteLine("Patched I2.Loc.LocalizationManager.TryGetTranslation -> RadicalNamePatch.PatchTranslation");

    // Patch 4: Player.RunMoveAI -> MoveBrain.AdjustTargetPos(this, ref this._aiTgtPos) right at IL_06b3
    // (after BOTH the pickup-chasing branch and the default projectile-avoidance loop converge,
    // right before the final Mathf.Approximately(pos.x, _aiTgtPos.x) movement step!)
    var playerType = gameAsm.MainModule.GetType("Player")
        ?? throw new InvalidOperationException("Player type not found");
    var runMoveAi = playerType.Methods.First(m => m.Name == "RunMoveAI" && m.Parameters.Count == 0);
    var aiTgtPosField = playerType.Fields.First(f => f.Name == "_aiTgtPos");
    var importedMoveAdjust = gameAsm.MainModule.ImportReference(moveAdjustMethod);

    var moveInstrs = runMoveAi.Body.Instructions;
    int approxIdx = -1;
    for (int i = 0; i < moveInstrs.Count; i++)
    {
        if ((moveInstrs[i].OpCode == OpCodes.Call || moveInstrs[i].OpCode == OpCodes.Callvirt)
            && moveInstrs[i].Operand is MethodReference mr
            && mr.Name == "Approximately")
        {
            approxIdx = i;
            break;
        }
    }
    if (approxIdx < 7)
    {
        throw new InvalidOperationException("Could not locate Mathf.Approximately inside Player.RunMoveAI");
    }

    // Pattern at IL_06b3..IL_06ce:
    //   [approxIdx - 7] ldarg.0
    //   [approxIdx - 6] call Transform Component::get_transform()
    //   [approxIdx - 5] callvirt Vector3 Transform::get_position()
    //   [approxIdx - 4] ldfld float Vector3::x
    //   [approxIdx - 3] ldarg.0
    //   [approxIdx - 2] ldflda Vector2 Player::_aiTgtPos
    //   [approxIdx - 1] ldfld float Vector2::x
    //   [approxIdx]     call bool Mathf::Approximately(float, float)
    int moveAnchorIdx = approxIdx - 7;
    var moveAnchor = moveInstrs[moveAnchorIdx];
    if (moveAnchor.OpCode != OpCodes.Ldarg_0)
    {
        throw new InvalidOperationException($"Unexpected opcode at Player.RunMoveAI IL_06b3 anchor: {moveAnchor.OpCode}");
    }

    // Replace anchor in-place with Nop so ALL branches targeting IL_06b3 (including pickup branch IL_0418) hit our hook!
    moveAnchor.OpCode = OpCodes.Nop;
    moveAnchor.Operand = null;

    var moveIl = runMoveAi.Body.GetILProcessor();
    var moveCursor = moveAnchor;
    void EmitMoveAfter(Instruction next)
    {
        moveIl.InsertAfter(moveCursor, next);
        moveCursor = next;
    }

    EmitMoveAfter(moveIl.Create(OpCodes.Ldarg_0));
    EmitMoveAfter(moveIl.Create(OpCodes.Ldarg_0));
    EmitMoveAfter(moveIl.Create(OpCodes.Ldflda, aiTgtPosField));
    EmitMoveAfter(moveIl.Create(OpCodes.Call, importedMoveAdjust));
    EmitMoveAfter(moveIl.Create(OpCodes.Ldarg_0));
    Console.WriteLine("Patched Player.RunMoveAI (final move converge) -> MoveBrain.AdjustTargetPos");

    // Patch 5: CannonballObj.Run -> MoveBrain.RegisterCannonball(tgtPos, previewLen, radius)
    var cannonballType = gameAsm.MainModule.GetType("CannonballObj")
        ?? throw new InvalidOperationException("CannonballObj type not found");
    var cannonRun = cannonballType.Methods.First(m => m.Name == "Run" && m.Parameters.Count == 6);
    var importedRegCannon = gameAsm.MainModule.ImportReference(registerCannonballMethod);

    var cannonIl = cannonRun.Body.GetILProcessor();
    var cannonFirst = cannonRun.Body.Instructions[0];
    cannonIl.InsertBefore(cannonFirst, cannonIl.Create(OpCodes.Ldarg_3));
    cannonIl.InsertBefore(cannonFirst, cannonIl.Create(OpCodes.Ldarg_S, cannonRun.Parameters[3]));
    cannonIl.InsertBefore(cannonFirst, cannonIl.Create(OpCodes.Ldarg_S, cannonRun.Parameters[4]));
    cannonIl.InsertBefore(cannonFirst, cannonIl.Create(OpCodes.Call, importedRegCannon));
    Console.WriteLine("Patched CannonballObj.Run -> MoveBrain.RegisterCannonball");

    // Patch 6: EnemyLaserObj.Init -> MoveBrain.RegisterLaser(startXfm, aimDir, previewLen, width)
    var enemyLaserType = gameAsm.MainModule.GetType("EnemyLaserObj")
        ?? throw new InvalidOperationException("EnemyLaserObj type not found");
    var laserInit = enemyLaserType.Methods.First(m => m.Name == "Init" && m.Parameters.Count == 7);
    var importedRegLaser = gameAsm.MainModule.ImportReference(registerLaserMethod);

    var laserIl = laserInit.Body.GetILProcessor();
    var laserFirst = laserInit.Body.Instructions[0];
    laserIl.InsertBefore(laserFirst, laserIl.Create(OpCodes.Ldarg_3));
    laserIl.InsertBefore(laserFirst, laserIl.Create(OpCodes.Ldarg_S, laserInit.Parameters[3]));
    laserIl.InsertBefore(laserFirst, laserIl.Create(OpCodes.Ldarg_S, laserInit.Parameters[4]));
    laserIl.InsertBefore(laserFirst, laserIl.Create(OpCodes.Ldarg_S, laserInit.Parameters[5]));
    laserIl.InsertBefore(laserFirst, laserIl.Create(OpCodes.Call, importedRegLaser));
    Console.WriteLine("Patched EnemyLaserObj.Init -> MoveBrain.RegisterLaser");

    // Patch 7: Player.Damage -> MoveBrain.OnPlayerDamaged(this, amt, dmgType) for compact hit telemetry in Player.log
    var playerDamage = playerType.Methods.First(m => m.Name == "Damage" && m.Parameters.Count == 2);
    var importedOnDamaged = gameAsm.MainModule.ImportReference(onDamagedMethod);
    var dmgIl = playerDamage.Body.GetILProcessor();
    var dmgFirst = playerDamage.Body.Instructions[0];
    dmgIl.InsertBefore(dmgFirst, dmgIl.Create(OpCodes.Ldarg_0));
    dmgIl.InsertBefore(dmgFirst, dmgIl.Create(OpCodes.Ldarg_1));
    dmgIl.InsertBefore(dmgFirst, dmgIl.Create(OpCodes.Ldarg_2));
    dmgIl.InsertBefore(dmgFirst, dmgIl.Create(OpCodes.Call, importedOnDamaged));
    Console.WriteLine("Patched Player.Damage -> MoveBrain.OnPlayerDamaged");

    gameAsm.Write(tempOut);
}

File.Move(tempOut, assemblyPath, overwrite: true);
Console.WriteLine("All patches applied successfully!");
return 0;

static bool IsGameRunning()
{
    try
    {
        var psi = new ProcessStartInfo("pgrep")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("BALL x PIT");
        using var p = Process.Start(psi);
        p?.WaitForExit(3000);
        return p != null && p.ExitCode == 0;
    }
    catch
    {
        return false;
    }
}
