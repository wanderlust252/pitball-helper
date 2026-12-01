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

                float score = ScoreButton(ui, btn, choices, activeChars);
                summary.Add($"{j}:{DescribeButton(btn, choices)}={score:0.#}");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = j;
                }
            }

            string partners = activeChars.Count > 0 ? string.Join("+", activeChars.ToArray()) : "Solo";
            string stateTag = BuildRosterLogTag();
            Debug.Log($"[SmartRadicalAI] ItemPicker ({partners} | {stateTag}) -> Picked #{bestIdx} | [{string.Join(", ", summary.ToArray())}]");

            return (bestIdx >= 0 && bestIdx < numChoices) ? bestIdx : fallbackIdx;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SmartRadicalAI] ItemPicker.ChooseBestUpgradeIndex exception: {ex}");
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

    /// <summary>
    /// Hooked inside LevelUpUI._RunAutopicker (kGotFuser -> SelectEvo) to pick the highest-tier Evolution
    /// instead of blindly clicking EvoSelectBtns[0].
    /// </summary>
    public static EvoSelectBtn ChooseBestEvoBtn(LevelUpUI ui)
    {
        try
        {
            if (ui == null || ui.EvoSelectBtns == null || ui.EvoSelectBtns.Length == 0)
            {
                return null;
            }

            ReloadTiersIfChanged();
            var activeChars = GetActivePartnerCharNames();

            EvoSelectBtn bestBtn = ui.EvoSelectBtns[0];
            float bestScore = float.NegativeInfinity;
            var summary = new List<string>(ui.EvoSelectBtns.Length);

            for (int i = 0; i < ui.EvoSelectBtns.Length; i++)
            {
                EvoSelectBtn btn = ui.EvoSelectBtns[i];
                if (btn == null || !btn.gameObject.activeInHierarchy)
                {
                    continue;
                }

                UpgradeInfo info = btn.GetInfo();
                if (info == null)
                {
                    continue;
                }

                float score = 0f;
                string label = info.name;
                HeroInfo h = info.ToHero();
                PassiveInfo p = info.ToPassive();
                if (h != null)
                {
                    label = h.Type.ToString();
                    score = GetConfiguredTierScore(label, activeChars) + ComputeHeroPropSynergy(h) + 10f;
                }
                else if (p != null)
                {
                    label = p.Type.ToString();
                    score = GetConfiguredTierScore(label, activeChars) + ComputePassivePropSynergy(p.Type) + 8f;
                }

                summary.Add($"{i}:{label}={score:0.#}");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestBtn = btn;
                }
            }

            string partners = activeChars.Count > 0 ? string.Join("+", activeChars.ToArray()) : "Solo";
            Debug.Log($"[SmartRadicalAI] FuserEvo ({partners}) -> [{string.Join(", ", summary.ToArray())}]");
            return bestBtn;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SmartRadicalAI] ItemPicker.ChooseBestEvoBtn exception: {ex}");
            return ui != null && ui.EvoSelectBtns != null && ui.EvoSelectBtns.Length > 0
                ? ui.EvoSelectBtns[0]
                : null;
        }
    }

    /// <summary>
    /// Replaces LevelUpUI.GetComboScore(int, HeroCombo) for both kPickUpgrade and kGotFuser.
    /// Returns > 0 when a Fusion is worthwhile, <= 0 to avoid bad combos or breaking pending Evolutions.
    /// </summary>
    public static float ScoreHeroCombo(LevelUpUI ui, int idx, HeroCombo combo)
    {
        try
        {
            if (BattleSaveData.I == null || BattleSaveData.I.Heroes == null)
            {
                return -9999f;
            }
            var heroes = BattleSaveData.I.Heroes;
            if (combo.Idx1 < 0 || combo.Idx1 >= heroes.Count || combo.Idx2 < 0 || combo.Idx2 >= heroes.Count)
            {
                return -9999f;
            }

            HeroInst h1 = heroes[combo.Idx1];
            HeroInst h2 = heroes[combo.Idx2];
            if (h1 == null || h2 == null || h1.Type == h2.Type)
            {
                return -9999f;
            }

            ReloadTiersIfChanged();
            var activeChars = GetActivePartnerCharNames();

            float score = 0f;

            // Avoid bad combos
            if (h1.IsBadCombo(h2))
            {
                score -= 60f;
            }

            // Never break a pending Evolution pair with another solo ball!
            HeroInfo inf1 = h1.GetInfo();
            HeroInfo inf2 = h2.GetInfo();
            for (int i = 0; i < heroes.Count; i++)
            {
                if (i == combo.Idx1 || i == combo.Idx2)
                {
                    continue;
                }
                HeroInst other = heroes[i];
                if (other == null || !other.IsSolo())
                {
                    continue;
                }
                HeroInfo otherInf = other.GetInfo();
                if (otherInf != null
                    && ((inf1 != null && otherInf.HasSynergy(inf1)) || (inf2 != null && otherInf.HasSynergy(inf2))))
                {
                    score -= 45f;
                }
            }

            // Reward complementary AOE / Status / Special mechanics
            bool aoe1 = h1.GetNumAOE() > 0;
            bool aoe2 = h2.GetNumAOE() > 0;
            bool eff1 = h1.GetNumHitEffects() > 0;
            bool eff2 = h2.GetNumHitEffects() > 0;
            bool spc1 = h1.GetNumSpecial() > 0;
            bool spc2 = h2.GetNumSpecial() > 0;

            bool complementary = (aoe1 != aoe2) || (eff1 != eff2) || spc1 || spc2;
            if (complementary)
            {
                score += 18f;
            }
            else if (aoe1 && aoe2)
            {
                // Double AOE is still decent if both are high-tier / merged
                score += 6f;
            }
            else
            {
                score -= 10f;
            }

            // Fusing already-evolved (merged) balls creates endgame powerhouses
            if (inf1 != null && inf1.IsMerged()) score += 18f;
            if (inf2 != null && inf2.IsMerged()) score += 18f;

            // Add configured tier average
            float t1 = inf1 != null ? GetConfiguredTierScore(inf1.Type.ToString(), activeChars) : 0f;
            float t2 = inf2 != null ? GetConfiguredTierScore(inf2.Type.ToString(), activeChars) : 0f;
            score += (t1 + t2) * 0.45f;

            // Freeing a ball slot when completely full is valuable
            if (heroes.Count >= StatUtl.GetMaxHeroes())
            {
                score += 8f;
            }

            Debug.Log($"[SmartRadicalAI] ComboEval #{idx} ({h1.Type}+{h2.Type}) = {score:0.#}");
            return score;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SmartRadicalAI] ItemPicker.ScoreHeroCombo exception: {ex}");
            return 0f;
        }
    }

    private static float ScoreButton(
        LevelUpUI ui,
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
                PassiveInfo evoPassive = btn.TgtInfo.ToPassive();
                if (evoHero != null)
                {
                    bonus += GetConfiguredTierScore(evoHero.Type.ToString(), activeChars);
                }
                else if (evoPassive != null)
                {
                    bonus += GetConfiguredTierScore(evoPassive.Type.ToString(), activeChars);
                }
            }
            return bonus;
        }

        // 2. Hero Combo (Fusion) button — evaluate actual combo quality instead of blind 250f
        if (btn.ChoiceType == LvlUpChoiceType.kHeroCombo)
        {
            var combos = FieldAvailCombos?.GetValue(ui) as List<HeroCombo>;
            if (combos != null && btn.ChoiceIdx >= 0 && btn.ChoiceIdx < combos.Count)
            {
                float cScore = ScoreHeroCombo(ui, btn.ChoiceIdx, combos[btn.ChoiceIdx]);
                return cScore > 0f ? (160f + cScore) : (-40f + cScore);
            }
            return 120f;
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
        bool partnerAtMaxSolo = false;
        int evolvedBallCount = 0;
        HeroInst ownedSelf = null;
        var heroes = BattleSaveData.I.Heroes;
        for (int i = 0; i < heroes.Count; i++)
        {
            HeroInst inst = heroes[i];
            HeroInfo instInfo = inst.GetInfo();
            if ((instInfo != null && instInfo.IsMerged()) || inst.IsCombo())
            {
                evolvedBallCount++;
            }
            if (inst.Type == heroInfo.Type)
            {
                if (ownedSelf == null || inst.Lvl > ownedSelf.Lvl)
                {
                    ownedSelf = inst;
                }
                continue;
            }
            if (inst.IsSolo() && instInfo != null && instInfo.HasSynergy(heroInfo))
            {
                synergyCount++;
                hasSoloPartner = true;
                if (inst.IsAtMaxSolo())
                {
                    partnerAtMaxSolo = true;
                }
            }
        }

        // Diminishing returns on chasing MORE ball evolutions once we already have 1-2 evolved carries!
        // Prevents blindly filling every ball slot with evolutions at the expense of S-tier Passives.
        float evoDriveScale = evolvedBallCount == 0 ? 1.0f : (evolvedBallCount == 1 ? 0.55f : 0.25f);

        // Value of the target Evolution(s) this ball leads into with our current roster
        float bestTargetEvoTier = GetBestTargetEvolutionTier(heroInfo, UpgradeType.kHero, activeChars);

        if (choice.IsNew)
        {
            int freeSlots = StatUtl.GetMaxHeroes() - heroes.Count;

            if (hasSoloPartner)
            {
                // Completes an evolution pair — strong for the 1st Evo, tapering off once we already have carries
                score += (22f + (synergyCount - 1) * 5f + bestTargetEvoTier * 0.30f) * evoDriveScale;
                if (partnerAtMaxSolo && (evolvedBallCount == 0 || bestTargetEvoTier >= 20f))
                {
                    score += 6f * evoDriveScale;
                }
            }
            else if (freeSlots <= 1)
            {
                // Last ball slot: discourage random non-synergy picks unless S-tier
                score -= 10f;
            }
            else if (freeSlots >= 2)
            {
                score += 3f;
            }
        }
        else
        {
            // Upgrading an existing ball toward Lv3 (Lvl==1 -> Lv2->Lv3!) for Evolution / higher DPS
            score += 12f;
            bool isLv2ToLv3 = ownedSelf != null && ownedSelf.IsSolo() && ownedSelf.Lvl == 1;
            if (hasSoloPartner)
            {
                score += (12f + bestTargetEvoTier * 0.20f) * evoDriveScale;
                if (isLv2ToLv3)
                {
                    // Finishing Lv3 unlocks Evolution on the very next Fuser
                    score += (partnerAtMaxSolo ? 16f : 10f) * evoDriveScale;
                }
            }
            else if (isLv2ToLv3)
            {
                score += 5f;
            }
            if (heroInfo.IsMerged())
            {
                // Upgrading an already evolved carry ball scales very strongly
                score += 20f;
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
        bool isMobility = IsMobilityPassive(passiveInfo.Type);

        // Count existing true defensive, sustain & mobility passives
        int ownedDefense = 0;
        int ownedSustain = 0;
        int ownedMobility = 0;
        var passives = BattleSaveData.I.Passives;
        if (passives != null)
        {
            for (int i = 0; i < passives.Count; i++)
            {
                PassiveInst p = passives[i];
                if (p == null) continue;
                if (IsDefensivePassive(p.Type)) ownedDefense++;
                if (IsSustainPassive(p.Type)) ownedSustain++;
                if (IsMobilityPassive(p.Type)) ownedMobility++;
            }
        }

        float hpRatio = 1f;
        if (BattleSaveData.I != null && UpgradeMgr.I != null && UpgradeMgr.I.MaxHealth > 0)
        {
            hpRatio = BattleSaveData.I.CurHealth / (float)UpgradeMgr.I.MaxHealth;
        }
        bool hasSustainBall = HasSustainBall();

        bool doublePassives = CharBattleInst.I.HasProp(CharProp.kDoublePassives);
        int maxPassives = StatUtl.GetMaxPassives();
        int currentPassives = passives != null ? passives.Count : 0;
        int freePassiveSlots = maxPassives - currentPassives;
        int maxDefTarget = doublePassives ? 3 : 2;
        int maxSusTarget = doublePassives ? 3 : 2;

        // Check Passive Evolution synergy (completing/upgrading pairs for S-tier evolved passives like Soul Reaver, Phantom Regalia, Deadeye's Impaler, Cornucopia!)
        bool hasPassiveEvoPartner = HasPassiveEvoSynergy(
            passiveInfo,
            passives,
            activeChars,
            out bool passivePartnerAtMax,
            out float bestPassiveEvoTier);

        PassiveInst ownedSelfPassive = null;
        if (passives != null)
        {
            for (int i = 0; i < passives.Count; i++)
            {
                if (passives[i] != null && passives[i].Type == passiveInfo.Type)
                {
                    ownedSelfPassive = passives[i];
                    break;
                }
            }
        }

        float baseTierScore = score;
        if (baseTierScore == 0f && passiveInfo.ShouldAIPick())
        {
            // Give unlisted passives a sensible baseline instead of flat 0 so decent passives can still be picked
            baseTierScore = 8f;
            score += 8f;
        }
        int heroCount = BattleSaveData.I.Heroes != null ? BattleSaveData.I.Heroes.Count : 0;

        if (choice.IsNew)
        {
            // Balance ball vs passive progression: strongly reward picking passives
            // when our passive roster is lagging behind our ball roster (passives multiply ALL balls' DPS!).
            if (freePassiveSlots > 0 && currentPassives < heroCount)
            {
                int gap = heroCount - currentPassives;
                if (baseTierScore >= 14f)
                {
                    score += 18f + gap * 5f;
                }
                else if (baseTierScore >= 8f)
                {
                    score += 8f + gap * 2.5f;
                }
            }
            else if (freePassiveSlots > 0 && baseTierScore >= 16f && currentPassives == heroCount)
            {
                score += 10f;
            }

            if (hasPassiveEvoPartner)
            {
                score += 22f + bestPassiveEvoTier * 0.30f;
                if (passivePartnerAtMax)
                {
                    score += 6f;
                }
            }

            // Strongly prioritize securing at least 1 TRUE Dodge/Block/Shield/Armor passive.
            // Keep early-game bonus gentle (+18) so it doesn't override ball Lv2->Lv3 / Evolutions,
            // then ramp up (+32) when slots run low or HP drops.
            if (isDefense)
            {
                if (ownedDefense == 0)
                {
                    score += (freePassiveSlots <= 2 || hpRatio < 0.65f) ? 32f : 18f;
                }
                else if (ownedDefense >= maxDefTarget)
                {
                    score -= 14f;
                }
            }

            // Mobility (Sneakers / AnointedWings / WindWeaver) is valuable for Space-Time dodge,
            // but tracked separately from true Defense so picking Sneakers doesn't block ProtectiveCharm/Armor.
            if (isMobility)
            {
                if (ownedMobility == 0 && freePassiveSlots >= 2)
                {
                    score += 12f;
                }
                else if (ownedMobility >= 2)
                {
                    score -= 10f;
                }
            }

            // Sustain/Heal/Vamp priority adapts to real-time HP and existing sustain balls (Vampire/Nosferatu/SoulSucker).
            if (isSustain)
            {
                if (ownedSustain == 0)
                {
                    if (hpRatio < 0.55f)
                    {
                        score += (freePassiveSlots <= 2) ? 44f : 34f;
                    }
                    else if (hasSustainBall && hpRatio >= 0.70f)
                    {
                        score += (freePassiveSlots <= 2) ? 16f : 10f;
                    }
                    else
                    {
                        score += (freePassiveSlots <= 2) ? 30f : 20f;
                    }
                }
                else if (ownedSustain >= maxSusTarget)
                {
                    score -= 14f;
                }
            }

            // Slot reservation guard: don't fill the very last passive slot with pure damage
            // if we still have zero survivability (unless this passive completes a Passive Evolution!).
            if (!isDefense && !isSustain && !hasPassiveEvoPartner)
            {
                int effectiveSurv = ownedDefense + ownedSustain + (hasSustainBall ? 1 : 0);
                if (effectiveSurv == 0 && freePassiveSlots <= 1)
                {
                    score -= 28f;
                }
                else if (effectiveSurv < 2 && freePassiveSlots <= 1)
                {
                    score -= 12f;
                }
            }
        }
        else
        {
            // Upgrading an already-owned passive scales the entire build (all balls + survivability)
            score += (isDefense || isSustain) ? 16f : 14f;
            if (hasPassiveEvoPartner)
            {
                score += 12f + bestPassiveEvoTier * 0.20f;
                if (ownedSelfPassive != null && ownedSelfPassive.Lvl == 1)
                {
                    score += passivePartnerAtMax ? 18f : 10f;
                }
            }
            if (passiveInfo.IsMerged())
            {
                score += 18f;
            }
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

    private static float GetBestTargetEvolutionTier(
        UpgradeInfo info,
        UpgradeType expectedType,
        List<string> activeChars)
    {
        if (info == null || info.Evolutions == null || info.Evolutions.Count == 0)
        {
            return 0f;
        }

        float bestTier = 0f;
        for (int i = 0; i < info.Evolutions.Count; i++)
        {
            UpgradeInfo evo = info.Evolutions[i];
            if (evo == null || !evo.IncludeInGame())
            {
                continue;
            }
            string evoKey = expectedType == UpgradeType.kHero
                ? evo.ToHero()?.Type.ToString()
                : evo.ToPassive()?.Type.ToString();
            if (string.IsNullOrEmpty(evoKey))
            {
                continue;
            }
            float t = GetConfiguredTierScore(evoKey, activeChars);
            if (t > bestTier)
            {
                bestTier = t;
            }
        }
        return bestTier;
    }

    private static bool HasPassiveEvoSynergy(
        PassiveInfo targetPassive,
        List<PassiveInst> ownedPassives,
        List<string> activeChars,
        out bool partnerAtMax,
        out float bestEvoTier)
    {
        partnerAtMax = false;
        bestEvoTier = 0f;
        if (targetPassive == null || targetPassive.Evolutions == null || ownedPassives == null || ownedPassives.Count == 0)
        {
            return false;
        }

        int targetIdx = targetPassive.GetIdx();
        bool found = false;

        for (int e = 0; e < targetPassive.Evolutions.Count; e++)
        {
            UpgradeInfo evo = targetPassive.Evolutions[e];
            if (evo == null || !evo.IncludeInGame() || evo.MergeComponents == null)
            {
                continue;
            }

            for (int r = 0; r < evo.MergeComponents.Length; r++)
            {
                UpgradeInfo[] recipe = evo.MergeComponents[r];
                if (recipe == null || recipe.Length < 2)
                {
                    continue;
                }

                bool containsTarget = false;
                bool hasOwnedOther = false;
                bool otherIsMax = false;

                for (int c = 0; c < recipe.Length; c++)
                {
                    UpgradeInfo comp = recipe[c];
                    if (comp == null || !comp.IncludeInGame() || comp.GetUpgradeType() != UpgradeType.kPassive)
                    {
                        continue;
                    }
                    int compIdx = comp.GetIdx();
                    if (compIdx == targetIdx)
                    {
                        containsTarget = true;
                    }
                    else
                    {
                        for (int k = 0; k < ownedPassives.Count; k++)
                        {
                            PassiveInst owned = ownedPassives[k];
                            if (owned != null && (int)owned.Type == compIdx)
                            {
                                hasOwnedOther = true;
                                if (!owned.CanUpgrade())
                                {
                                    otherIsMax = true;
                                }
                                break;
                            }
                        }
                    }
                }

                if (containsTarget && hasOwnedOther)
                {
                    found = true;
                    if (otherIsMax)
                    {
                        partnerAtMax = true;
                    }
                    PassiveInfo evoP = evo.ToPassive();
                    if (evoP != null)
                    {
                        float t = GetConfiguredTierScore(evoP.Type.ToString(), activeChars);
                        if (t > bestEvoTier)
                        {
                            bestEvoTier = t;
                        }
                    }
                }
            }
        }

        return found;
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
            case PassiveType.kSilverBlindfold:
            case PassiveType.kHandFan:
                return true;
            default:
                return false;
        }
    }

    private static bool IsMobilityPassive(PassiveType type)
    {
        switch (type)
        {
            case PassiveType.kAnointedWings:
            case PassiveType.kSneakers:
            case PassiveType.kWindWeaver:
                return true;
            default:
                return false;
        }
    }

    private static bool HasSustainBall()
    {
        if (BattleSaveData.I == null || BattleSaveData.I.Heroes == null)
        {
            return false;
        }
        var heroes = BattleSaveData.I.Heroes;
        for (int i = 0; i < heroes.Count; i++)
        {
            HeroInst h = heroes[i];
            if (h == null) continue;
            if (h.HasType(HeroType.kVampire)
                || h.HasType(HeroType.kVampireLord)
                || h.HasType(HeroType.kLeech)
                || h.HasType(HeroType.kMosquito)
                || h.HasType(HeroType.kMosquitoKing)
                || h.HasType(HeroType.kMosquitoKingdom)
                || h.HasType(HeroType.kNosferatu)
                || h.HasType(HeroType.kSoulSucker))
            {
                return true;
            }
        }
        return false;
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

    private static string BuildRosterLogTag()
    {
        try
        {
            var heroes = BattleSaveData.I?.Heroes;
            var passives = BattleSaveData.I?.Passives;
            int hCount = heroes != null ? heroes.Count : 0;
            int evoCount = 0;
            if (heroes != null)
            {
                for (int i = 0; i < heroes.Count; i++)
                {
                    var inf = heroes[i]?.GetInfo();
                    if ((inf != null && inf.IsMerged()) || (heroes[i] != null && heroes[i].IsCombo()))
                    {
                        evoCount++;
                    }
                }
            }
            int pCount = passives != null ? passives.Count : 0;
            int defCount = 0;
            int susCount = 0;
            if (passives != null)
            {
                for (int i = 0; i < passives.Count; i++)
                {
                    if (passives[i] == null) continue;
                    if (IsDefensivePassive(passives[i].Type)) defCount++;
                    if (IsSustainPassive(passives[i].Type)) susCount++;
                }
            }
            int hpPct = (BattleSaveData.I != null && UpgradeMgr.I != null && UpgradeMgr.I.MaxHealth > 0)
                ? Mathf.RoundToInt((BattleSaveData.I.CurHealth / (float)UpgradeMgr.I.MaxHealth) * 100f)
                : 100;
            return $"balls={hCount}(evo={evoCount}) passives={pCount}/{StatUtl.GetMaxPassives()}(def={defCount},sus={susCount}) hp={hpPct}%";
        }
        catch
        {
            return "roster=?";
        }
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

            DateTime writeTime = File.GetLastWriteTime(iniPath);
            if (writeTime == _lastConfigWriteUtc)
            {
                return;
            }

            _lastConfigWriteUtc = writeTime;
            TierTables.Clear();

            string currentSection = "Global";
            TierTables[currentSection] = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            string content = File.ReadAllText(iniPath);
            string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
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
        catch (Exception ex)
        {
            Debug.LogWarning($"[SmartRadicalAI] ItemPicker.ReloadTiersIfChanged exception: {ex}");
        }
    }
}
