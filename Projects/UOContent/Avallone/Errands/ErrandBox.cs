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

    // A supply run's crate is this same item under another name and picture, so that no new kind of item is ever saved.
    public ErrandBox(int errand, string receiver, string cargo = null) : base(cargo == null ? 0x9AA : 0x9A9)
    {
        _errand = errand;
        var what = cargo == null ? "a locked box" : $"a crate of {cargo}";
        Name = string.IsNullOrWhiteSpace(receiver) ? what : $"{what} for {receiver}";
        KeyValue = (uint)Utility.RandomMinMax(1, int.MaxValue); // never 0, and no key is ever made for it
        LockLevel = ILockpickable.CannotPick;
        MaxLockLevel = 0;
        RequiredSkill = 100;
        Locked = true;
    }

    public override double DefaultWeight => 4.0;
}
