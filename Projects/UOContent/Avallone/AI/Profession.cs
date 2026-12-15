using System;
using System.Collections.Generic;
using Server.Mobiles;

namespace Server.Avallone.AI;

// Profession and expertise, build 1 - the shard side. Design: wiki Projects/Avallone-Profession-Expertise-Design.md,
// section 6.1. An ordinary townsfolk conversation request carries the character's own learned skills of 30.0 and up -
// the base value, never the bonus from worn items - in tenths under the game's own skill names, and whether the
// character is a woman (for a trade word that differs). That is all the shard does: which skill is a trade, the rank
// word and whether anything is said belong to the brain (brain/trades.json). Nothing is stored, nothing is recorded.
// Off (the default) = the field is not sent and nothing differs from before; an older brain ignores the field.
public static class Profession
{
    // Below the brain's own floor (50.0), so that floor can be lowered in its file without a shard change.
    public const int Floor = 300;

    public static bool Enabled { get; private set; }

    public static void Configure() =>
        Enabled = ServerConfiguration.GetOrUpdateSetting("avallone.ai.profession", false);

    // null = off, not a player, or no skill at the floor: the request is exactly as before.
    public static ProfessionAsk For(Mobile player)
    {
        if (!Enabled || player is not PlayerMobile { Deleted: false } pm)
        {
            return null;
        }

        var skills = new Dictionary<string, int>();
        for (var i = 0; i < pm.Skills.Length; i++)
        {
            var skill = pm.Skills[i];
            if (skill != null && skill.BaseFixedPoint >= Floor)
            {
                skills[skill.SkillName.ToString()] = skill.BaseFixedPoint;
            }
        }

        return skills.Count == 0 ? null : new ProfessionAsk(skills, pm.Female);
    }

    // Scoped, so a test never leaves the switch on behind it.
    internal static IDisposable EnabledForTests(bool on)
    {
        var was = Enabled;
        Enabled = on;
        return new Restore(was);
    }

    private sealed class Restore(bool was) : IDisposable
    {
        public void Dispose() => Enabled = was;
    }
}
