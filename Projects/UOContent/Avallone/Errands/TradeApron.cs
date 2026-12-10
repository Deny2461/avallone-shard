using System;
using ModernUO.Serialization;
using Server.Items;

namespace Server.Avallone.Errands;

// A supplier's gift for the crafting trades, a reward meant to be worth the effort (the owner, 2026-11-30):
// a blessed apron that adds to one craft skill while it is worn.
//
// The bonus is the apron's own skill mod and does NOT obey the skill's cap, exactly as the gloves of mining do
// (GlovesOfMining.cs). The stock "skill bonus" property on clothing does obey the cap (AOS.cs, AosSkillBonuses.AddTo
// sets ObeyCap), which would give a grandmaster nothing at all - and a gift worth nothing was the complaint.
[SerializationGenerator(0, false)]
public partial class TradeApron : HalfApron
{
    public const int MostBonus = 10;

    private SkillMod _skillMod;

    [SerializableField(0, setter: "private")]
    private SkillName _skill;

    [SerializableField(1, setter: "private")]
    private int _bonus;

    [Constructible]
    public TradeApron(SkillName skill, int bonus = 5)
    {
        _skill = skill;
        _bonus = Math.Clamp(bonus, 1, MostBonus);
        LootType = LootType.Blessed;
        Name = NameFor(skill);
    }

    public static string NameFor(SkillName skill) =>
        skill switch
        {
            SkillName.Carpentry  => "a carpenter's apron",
            SkillName.Fletching  => "a bowyer's apron",
            SkillName.Tailoring  => "a tailor's apron",
            SkillName.Inscribe   => "a scribe's apron",
            SkillName.Blacksmith => "a smith's apron",
            SkillName.Tinkering  => "a tinker's apron",
            SkillName.Alchemy    => "an alchemist's apron",
            _                    => "a craftsman's apron"
        };

    private string ModName => $"TradeApron{_skill}";

    private void Wear(Mobile mobile)
    {
        _skillMod?.Remove();
        _skillMod = null;
        if (_bonus > 0 && mobile != null)
        {
            _skillMod = new DefaultSkillMod(_skill, ModName, true, _bonus);
            mobile.AddSkillMod(_skillMod);
        }
    }

    public override void OnAdded(IEntity parent)
    {
        base.OnAdded(parent);
        if (parent is Mobile mobile)
        {
            Wear(mobile);
        }
    }

    public override void OnRemoved(IEntity parent)
    {
        base.OnRemoved(parent);
        _skillMod?.Remove();
        _skillMod = null;
    }

    public override void GetProperties(IPropertyList list)
    {
        base.GetProperties(list);
        if (_bonus > 0)
        {
            // "~1_skillname~ +~2_val~": the fifth skill-bonus line, so it cannot meet one of the stock four above it
            list.Add(1060455, $"{AosSkillBonuses.GetLabel(_skill):#}\t{_bonus}");
        }
    }

    [AfterDeserialization]
    private void AfterDeserialization()
    {
        // a skill mod is not saved with its wearer (the gloves of mining put theirs back the same way)
        if (Parent is Mobile mobile)
        {
            Wear(mobile);
        }
    }
}
