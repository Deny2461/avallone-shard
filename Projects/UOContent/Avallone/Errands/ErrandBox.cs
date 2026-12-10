using ModernUO.Serialization;
using Server.Items;

namespace Server.Avallone.Errands;

// Errands build 3 (design: Projects/Avallone-Locked-Box-Design.md in the wiki; the idea is the owner's, 2026-11-24:
// a plain locked box now, with lockpicking and rare contents to build into it later). A box a townsperson
// gives a traveller to carry to someone in another town.
//
// It is a REAL locked container, so that the later builds are a change of these settings and not a second item: locked,
// a lock level of 0 (LockPick.cs and Spells/Third/Unlock.cs both refuse that), its own random key number and no key.
// It holds nothing in this build. It is an ordinary item: it can be left on a corpse and lost, and it can be insured
// (Engines/Insurance/Insurance.cs). The errand it belongs to is written on it; the errand's row holds its serial.
[SerializationGenerator(0, false)]
public partial class ErrandBox : LockableContainer
{
    [SerializableField(0, setter: "private")]
    private int _errand;

    public ErrandBox(int errand, string receiver) : base(0x9AA)
    {
        _errand = errand;
        Name = string.IsNullOrWhiteSpace(receiver) ? "a locked box" : $"a locked box for {receiver}";
        KeyValue = (uint)Utility.RandomMinMax(1, int.MaxValue); // never 0, and no key is ever made for it
        LockLevel = ILockpickable.CannotPick;
        MaxLockLevel = 0;
        RequiredSkill = 100;
        Locked = true;
    }

    public override double DefaultWeight => 4.0;
}
