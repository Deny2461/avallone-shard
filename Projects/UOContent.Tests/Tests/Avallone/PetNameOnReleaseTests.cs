using System;
using System.Collections.Generic;
using Server;
using Server.Avallone;
using Server.Mobiles;
using UOContent.Tests.Mobiles.AI;
using Xunit;

namespace UOContent.Tests.Avallone;

// the owner, 2026-11-25: a pet he renamed went back to its plain name when released, so he could not tell which animals he
// had already tamed. avallone.keepPetNameOnRelease keeps the given name; off is stock.
[Collection("Sequential UOContent Tests")]
public class PetNameOnReleaseTests : IDisposable
{
    private readonly List<Mobile> _created = new();
    private readonly bool _was = AvalloneRules.KeepPetNameOnRelease;

    private (PlayerMobile master, PetTestStub pet) Spawn(Point3D masterLoc, Point3D petLoc)
    {
        var pair = PetTestSetup.SpawnControlledPet(masterLoc, petLoc);
        _created.Add(pair.master);
        _created.Add(pair.pet);
        return pair;
    }

    public void Dispose()
    {
        AvalloneRules.KeepPetNameOnRelease = _was;
        foreach (var m in _created)
        {
            m?.Delete();
        }

        _created.Clear();
    }

    [Fact]
    public void WithTheSwitchOn_AReleasedPetKeepsItsGivenName_ReleasedByHandOrGoneWild()
    {
        AvalloneRules.KeepPetNameOnRelease = true;
        var (masterA, petA) = Spawn(new Point3D(1000, 1000, 0), new Point3D(1001, 1000, 0));
        var (_, petB) = Spawn(new Point3D(1100, 1100, 0), new Point3D(1101, 1100, 0));
        petA.Name = "done one";
        petB.Name = "done two";

        petA.IssueOrder(OrderType.Release, masterA); // the owner releases it
        petB.ControlOrder = OrderType.Release;       // what the loyalty drain does

        Assert.Equal("done one", petA.Name);
        Assert.Equal("done two", petB.Name);
        // everything else about a release is as stock
        Assert.False(petA.Controlled);
        Assert.Null(petA.ControlMaster);
        Assert.True(petA.PendingDeleteTimer?.Running);
        Assert.False(petB.Controlled);
    }

    [Fact]
    public void WithTheSwitchOff_AReleasedPetLosesItsName_AsStock()
    {
        AvalloneRules.KeepPetNameOnRelease = false;
        var (master, pet) = Spawn(new Point3D(1000, 1000, 0), new Point3D(1001, 1000, 0));
        pet.Name = "done one";

        pet.IssueOrder(OrderType.Release, master);

        Assert.Null(pet.Name);
    }
}
