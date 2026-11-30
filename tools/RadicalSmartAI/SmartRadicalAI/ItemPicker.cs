using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace SmartRadicalAI;

public static class ItemPicker
{
    private static readonly FieldInfo FieldNumChoices =
        typeof(LevelUpUI).GetField("_numUpgradeChoices", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo FieldChoices =
        typeof(LevelUpUI).GetField("_choices", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo FieldAvailCombos =
        typeof(LevelUpUI).GetField("_availHCombos", BindingFlags.Instance | BindingFlags.NonPublic);

    private static DateTime _lastConfigWriteUtc = DateTime.MinValue;
    private static readonly Dictionary<string, Dictionary<string, float>> TierTables =
        new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);

    public static int ChooseBestUpgradeIndex(LevelUpUI ui, int fallbackIdx)
    {
        try
        {
            if (ui == null || ui.Btns == null || ui.Btns.Length == 0)
            {
                return fallbackIdx;
            }

            int numChoices = FieldNumChoices != null ? (int)FieldNumChoices.GetValue(ui) : 0;
            if (numChoices <= 0 || numChoices > ui.Btns.Length)
            {
                return fallbackIdx;
            }

            ReloadTiersIfChanged();

            var choices = FieldChoices?.GetValue(ui) as List<UpgradeChoice>;
            var activeChars = GetActivePartnerCharNames();

            float bestScore = float.NegativeInfinity;
            int bestIdx = fallbackIdx;
            var summary = new List<string>(numChoices);

            for (int j = 0; j < numChoices; j++)
            {
                LevelUpBtn btn = ui.Btns[j];
                if (btn == null)
                {
                    continue;
                }

                float score = ScoreButton(btn, choices, activeChars);
                summary.Add($"{j}:{DescribeButton(btn, choices)}={score:0.#}");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = j;
                }
            }

            string partners = activeChars.Count > 0 ? string.Join("+", activeChars.ToArray()) : "Solo";
            Debug.Log($"[SmartRadicalAI] ItemPicker ({partners}) -> Picked #{bestIdx} | [{string.Join(", ", summary.ToArray())}]");

            return (bestIdx >= 0 && bestIdx < numChoices) ? bestIdx : fallbackIdx;
        }
        catch
        {
            return fallbackIdx;
        }
    }

    private static string DescribeButton(LevelUpBtn btn, List<UpgradeChoice> choices)
    {
        if (btn.ChoiceType == LvlUpChoiceType.kMerge)
        {
            var h = btn.TgtInfo?.ToHero();
            return h != null ? $"EVO({h.Type})" : "EVO";
        }
        if (btn.ChoiceType == LvlUpChoiceType.kHeroCombo)
        {
            return "FUSION";
        }
        if (btn.ChoiceType == LvlUpChoiceType.kNormal && choices != null
            && btn.ChoiceIdx >= 0 && btn.ChoiceIdx < choices.Count)
        {
            var c = choices[btn.ChoiceIdx];
            if (c.Type == UpgradeType.kHero && c.Info?.ToHero() != null)
                return $"{c.Info.ToHero().Type}{(c.IsNew ? "(new)" : "(up)")}";
            if (c.Type == UpgradeType.kPassive && c.Info?.ToPassive() != null)
                return $"{c.Info.ToPassive().Type}{(c.IsNew ? "(new)" : "(up)")}";
        }
        return btn.ChoiceType.ToString();
    }

    private static float ScoreButton(
        LevelUpBtn btn,
        List<UpgradeChoice> choices,
        List<string> activeChars)
    {
        // 1. Evolution merge button — almost always highest priority
        if (btn.ChoiceType == LvlUpChoiceType.kMerge)
        {
            float bonus = 1000f;
            if (btn.TgtInfo != null)
            {
                HeroInfo evoHero = btn.TgtInfo.ToHero();
                if (evoHero != null)
                {
                    bonus += GetConfiguredTierScore(evoHero.Type.ToString(), activeChars);
                }
            }
            return bonus;
        }

        // 2. Hero Combo (Fusion) button
        if (btn.ChoiceType == LvlUpChoiceType.kHeroCombo)
        {
            return 250f;
        }

        // 3. Normal upgrade / new ball / new passive
        if (btn.ChoiceType == LvlUpChoiceType.kNormal && choices != null
            && btn.ChoiceIdx >= 0 && btn.ChoiceIdx < choices.Count)
        {
            UpgradeChoice choice = choices[btn.ChoiceIdx];
            if (choice.Type == UpgradeType.kHero)
            {
                return ScoreHeroChoice(choice, activeChars);
            }
            if (choice.Type == UpgradeType.kPassive)
            {
                return ScorePassiveChoice(choice, activeChars);
            }
            return 5f;
        }

        return 0f;
    }

    private static float ScoreHeroChoice(UpgradeChoice choice, List<string> activeChars)
    {
        HeroInfo heroInfo = choice.Info.ToHero();
        if (heroInfo == null)
        {
            return 0f;
        }

        string key = heroInfo.Type.ToString();
        float score = GetConfiguredTierScore(key, activeChars);

        // Synergy & evolution progress with currently equipped balls
        int synergyCount = 0;
        bool hasSoloPartner = false;
        var heroes = BattleSaveData.I.Heroes;
        for (int i = 0; i < heroes.Count; i++)
        {
            HeroInst inst = heroes[i];
            if (inst.Type == heroInfo.Type)
            {
                continue;
            }
            HeroInfo other = inst.GetInfo();
            if (inst.IsSolo() && other != null && other.HasSynergy(heroInfo))
            {
                synergyCount++;
                hasSoloPartner = true;
            }
        }

        if (choice.IsNew)
        {
            int freeSlots = StatUtl.GetMaxHeroes() - heroes.Count;

            if (hasSoloPartner)
            {
                // Completes an evolution pair!
                score += 32f + (synergyCount - 1) * 8f;
            }
            else if (freeSlots <= 1)
            {
                // Last ball slot: discourage random non-synergy picks unless S-tier
                score -= 10f;
            }
            else if (freeSlots >= 2)
            {
                score += 4f;
            }
        }
        else
        {
            // Upgrading an existing ball toward Lv3 for Evolution / higher DPS
            score += 12f;
            if (hasSoloPartner)
            {
                score += 18f;
            }
            if (heroInfo.IsMerged())
            {
                // Upgrading an already evolved ball scales very strongly
                score += 22f;
            }
        }

        // Dynamic CharProp synergy (works automatically for all 31 characters & combos)
        score += ComputeHeroPropSynergy(heroInfo);

        if (choice.IsNew && !choice.Info.ShouldAIPick())
        {
            score -= 30f;
        }

        return score;
    }

    private static float ScorePassiveChoice(UpgradeChoice choice, List<string> activeChars)
    {
        PassiveInfo passiveInfo = choice.Info.ToPassive();
        if (passiveInfo == null)
        {
            return 0f;
        }

        string key = passiveInfo.Type.ToString();
        float score = GetConfiguredTierScore(key, activeChars);

        if (choice.IsNew && !passiveInfo.ShouldAIPick())
        {
            score -= 35f;
        }

        bool isDefense = IsDefensivePassive(passiveInfo.Type);
        bool isSustain = IsSustainPassive(passiveInfo.Type);

        // Count existing defensive & sustain passives to maintain a healthy offense/defense balance
        int ownedDefense = 0;
        int ownedSustain = 0;
        var passives = BattleSaveData.I.Passives;
        if (passives != null)
        {
            for (int i = 0; i < passives.Count; i++)
            {
                PassiveInst p = passives[i];
                if (p == null) continue;
                if (IsDefensivePassive(p.Type)) ownedDefense++;
                if (IsSustainPassive(p.Type)) ownedSustain++;
            }
        }

        bool doublePassives = CharBattleInst.I.HasProp(CharProp.kDoublePassives);
        int maxPassives = StatUtl.GetMaxPassives();
        int currentPassives = passives != null ? passives.Count : 0;
        int freePassiveSlots = maxPassives - currentPassives;
        int maxDefTarget = doublePassives ? 3 : 2;
        int maxSusTarget = doublePassives ? 3 : 2;

        if (choice.IsNew)
        {
            // Strongly prioritize securing at least 1 Dodge/Block/Shield/Armor passive
            if (isDefense)
            {
                if (ownedDefense == 0)
                {
                    score += (freePassiveSlots <= 2) ? 38f : 26f;
                }
                else if (ownedDefense >= maxDefTarget)
                {
                    score -= 14f;
                }
            }

            // Strongly prioritize securing at least 1 Sustain/Heal/Vamp passive
            if (isSustain)
            {
                if (ownedSustain == 0)
                {
                    score += (freePassiveSlots <= 2) ? 34f : 24f;
                }
                else if (ownedSustain >= maxSusTarget)
                {
                    score -= 14f;
                }
            }

            // Slot reservation guard: don't fill the very last passive slot with pure damage
            // if we still have zero survivability (no defense and no sustain).
            if (!isDefense && !isSustain)
            {
                int totalSurv = ownedDefense + ownedSustain;
                if (totalSurv == 0 && freePassiveSlots <= 1)
                {
                    score -= 28f;
                }
                else if (totalSurv < 2 && freePassiveSlots <= 1)
                {
                    score -= 12f;
                }
            }
        }
        else
        {
            // Upgrading an already-owned passive (give defensive/sustain upgrades a slight extra boost)
            score += (isDefense || isSustain) ? 12f : 8f;
        }

        // Dynamic CharProp synergy for passives
        score += ComputePassivePropSynergy(passiveInfo.Type);

        // Hoary Hoarder (double passives) gets extra value from picking strong passives early
        if (doublePassives)
        {
            score += 8f;
        }

        return score;
    }

    private static bool IsDefensivePassive(PassiveType type)
    {
        switch (type)
        {
            case PassiveType.kHandMirror:
            case PassiveType.kProtectiveCharm:
            case PassiveType.kGhostlyShield:
            case PassiveType.kSwordBreaker:
            case PassiveType.kBulwark:
            case PassiveType.kSpikedShield:
            case PassiveType.kArmor:
            case PassiveType.kBabyArmor:
            case PassiveType.kIronOnesie:
            case PassiveType.kAnointedWings:
            case PassiveType.kSneakers:
            case PassiveType.kWindWeaver:
            case PassiveType.kSilverBlindfold:
            case PassiveType.kHandFan:
            case PassiveType.kFrozenSpike:
            case PassiveType.kThorns:
                return true;
            default:
                return false;
        }
    }

    private static bool IsSustainPassive(PassiveType type)
    {
        switch (type)
        {
            case PassiveType.kSoulReaver:
            case PassiveType.kVampiresKiss:
            case PassiveType.kVampiricSword:
            case PassiveType.kOverheal:
            case PassiveType.kHealerEffigy:
            case PassiveType.kBandageRoll:
            case PassiveType.kRobotHeart:
            case PassiveType.kTeardrop:
            case PassiveType.kCradle:
                return true;
            default:
                return false;
        }
    }

    private static float ComputeHeroPropSynergy(HeroInfo heroInfo)
    {
        float bonus = 0f;
        bool hasAoe = heroInfo.AOETypes != null && heroInfo.AOETypes.Count > 0;
        bool hasStatus = heroInfo.HitEffects != null && heroInfo.HitEffects.Count > 0;

        if (CharBattleInst.I.HasProp(CharProp.kNoBallDamage))
        {
            // Characters like Sisyphus/Embedded rely on AOE & status ticks rather than direct ball hits
            if (hasAoe) bonus += 16f;
            if (hasStatus) bonus += 14f;
            if (!hasAoe && !hasStatus) bonus -= 12f;
        }

        if (CharBattleInst.I.HasProp(CharProp.kLobBalls)
            || CharBattleInst.I.HasProp(CharProp.kBoomerang)
            || CharBattleInst.I.HasProp(CharProp.kReturnOrbit)
            || CharBattleInst.I.HasProp(CharProp.kReturnAimOrbit))
        {
            if (hasAoe) bonus += 10f;
            if (hasStatus) bonus += 6f;
        }

        if (CharBattleInst.I.HasProp(CharProp.kDoubleBalls)
            || CharBattleInst.I.HasProp(CharProp.kMultiHero)
            || CharBattleInst.I.HasProp(CharProp.kShotgun))
        {
            if (hasStatus) bonus += 8f;
            if (hasAoe) bonus += 6f;
        }

        if (CharBattleInst.I.HasProp(CharProp.kPierceUntilWall)
            || CharBattleInst.I.HasProp(CharProp.kNoEnemyBounce))
        {
            if (hasStatus) bonus += 8f;
        }

        return bonus;
    }

    private static float ComputePassivePropSynergy(PassiveType type)
    {
        float bonus = 0f;

        if (CharBattleInst.I.HasProp(CharProp.kNoBallDamage))
        {
            switch (type)
            {
                case PassiveType.kMagicStaff:
                case PassiveType.kTestTube:
                case PassiveType.kLiquidFlame:
                case PassiveType.kCorpseExplosion:
                case PassiveType.kTormentersMask:
                case PassiveType.kWretchedOnion:
                case PassiveType.kCursedElixir:
                case PassiveType.kVoodooDoll:
                case PassiveType.kVolatileExplosive:
                case PassiveType.kWrappedExplosive:
                    bonus += 16f;
                    break;
                case PassiveType.kAddHeroDamage:
                case PassiveType.kSilverBullet:
                    bonus -= 10f;
                    break;
            }
        }

        if (CharBattleInst.I.HasProp(CharProp.kPierceUntilWall)
            || CharBattleInst.I.HasProp(CharProp.kNoEnemyBounce)
            || CharBattleInst.I.HasProp(CharProp.kBackBallBounce))
        {
            switch (type)
            {
                case PassiveType.kBackstabDagger:
                case PassiveType.kEtherealCloak:
                case PassiveType.kPhantomRegalia:
                case PassiveType.kGhostlyCorset:
                case PassiveType.kShadowBlade:
                case PassiveType.kPiercingRounds:
                case PassiveType.kReachersSpear:
                case PassiveType.kReachersDrill:
                    bonus += 15f;
                    break;
            }
        }

        if (CharBattleInst.I.HasProp(CharProp.kAlwaysShoot)
            || CharBattleInst.I.HasProp(CharProp.kShotgun)
            || CharBattleInst.I.HasProp(CharProp.kDoubleBalls))
        {
            switch (type)
            {
                case PassiveType.kBabyRattle:
                case PassiveType.kAddFollowerDamage:
                case PassiveType.kSlingshot:
                case PassiveType.kCornucopia:
                case PassiveType.kBow:
                case PassiveType.kLoversQuiver:
                case PassiveType.kDeadeyesCross:
                case PassiveType.kDeadeyesAmulet:
                case PassiveType.kDeadeyesImpaler:
                case PassiveType.kGraciousImpaler:
                case PassiveType.kSilverBullet:
                case PassiveType.kMidnightOil:
                case PassiveType.kRelentlessWhip:
                    bonus += 12f;
                    break;
            }
        }

        if (CharBattleInst.I.HasProp(CharProp.kBrickBreaker))
        {
            switch (type)
            {
                case PassiveType.kSneakers:
                case PassiveType.kAnointedWings:
                case PassiveType.kRubberHeadband:
                case PassiveType.kWagonWheel:
                case PassiveType.kArdentTire:
                case PassiveType.kMagnet:
                    bonus += 14f;
                    break;
            }
        }

        if (CharBattleInst.I.HasProp(CharProp.kPlayerAOE)
            || CharBattleInst.I.HasProp(CharProp.kRepellant))
        {
            switch (type)
            {
                case PassiveType.kVampiricSword:
                case PassiveType.kSoulReaver:
                case PassiveType.kOverheal:
                case PassiveType.kHealerEffigy:
                case PassiveType.kArmor:
                case PassiveType.kMagnet:
                case PassiveType.kVampiresKiss:
                    bonus += 12f;
                    break;
            }
        }

        return bonus;
    }

    private static List<string> GetActivePartnerCharNames()
    {
        var result = new List<string>(2);
        try
        {
            foreach (CharType ct in Enum.GetValues(typeof(CharType)))
            {
                if (ct == CharType.kNum || ct == CharType.kRadicalAI)
                {
                    continue;
                }
                if (CharBattleInst.I.HasType(ct))
                {
                    result.Add(ct.ToString());
                }
            }
        }
        catch
        {
        }
        return result;
    }

    private static float GetConfiguredTierScore(string itemKey, List<string> activeChars)
    {
        float score = 0f;
        if (TierTables.TryGetValue("Global", out var globalTable)
            && globalTable.TryGetValue(itemKey, out float gVal))
        {
            score += gVal;
        }

        for (int i = 0; i < activeChars.Count; i++)
        {
            if (TierTables.TryGetValue(activeChars[i], out var charTable)
                && charTable.TryGetValue(itemKey, out float cVal))
            {
                score += cVal;
            }
        }

        return score;
    }

    private static void ReloadTiersIfChanged()
    {
        try
        {
            string dllDir = Path.GetDirectoryName(typeof(ItemPicker).Assembly.Location);
            if (string.IsNullOrEmpty(dllDir))
            {
                return;
            }

            string iniPath = Path.Combine(dllDir, "RadicalItemTiers.ini");
            if (!File.Exists(iniPath))
            {
                return;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(iniPath);
            if (writeUtc == _lastConfigWriteUtc)
            {
                return;
            }

            _lastConfigWriteUtc = writeUtc;
            TierTables.Clear();

            string currentSection = "Global";
            TierTables[currentSection] = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawLine in File.ReadAllLines(iniPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                {
                    continue;
                }

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    currentSection = line.Substring(1, line.Length - 2).Trim();
                    if (!TierTables.ContainsKey(currentSection))
                    {
                        TierTables[currentSection] = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                    }
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string k = line.Substring(0, eq).Trim();
                string vStr = line.Substring(eq + 1).Trim();
                if (float.TryParse(vStr, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float v))
                {
                    TierTables[currentSection][k] = v;
                }
            }
        }
        catch
        {
        }
    }
}
