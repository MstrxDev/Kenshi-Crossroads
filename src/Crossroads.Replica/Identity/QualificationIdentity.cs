// Qualification 2 experiment only. Not an upstream or production identity API.
using System.Globalization;
using Meitou.Data.Fcs;
using Meitou.Data.Save;

namespace Meitou.Simulation;

public readonly record struct QualificationPerson(Guid World, ulong Number)
{
    public override string ToString() => World.ToString("N") + ":" + Number.ToString(CultureInfo.InvariantCulture);
    public static QualificationPerson? Parse(string? value)
    {
        if (value is null) return null;
        var parts = value.Split(':');
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var world) && world != Guid.Empty
            && ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? new(world,n) : null;
    }
}

public static class QualificationIdentityFields
{
    public const string World = "qualification2 world v1";
    public const string Next = "qualification2 next person v1";
    public const string Person = "qualification2 person v1";
}

public sealed partial class World
{
    Guid? qualificationWorld;
    ulong qualificationNext;
    public Guid? QualificationWorld => qualificationWorld;
    public ulong QualificationNext => qualificationNext;

    public void ConfigureQualificationIdentity(Guid world)
    {
        if (world == Guid.Empty || Tick != 0 || Characters.Count != 0 || qualificationWorld is not null)
            throw new InvalidOperationException("Configure only a new, empty qualification world.");
        qualificationWorld = world;
        qualificationNext = 1;
    }
    internal QualificationPerson? AllocateQualificationPerson()
    {
        if (qualificationWorld is not { } world) return null;
        ulong n = qualificationNext;
        qualificationNext = checked(n + 1);
        return new(world,n);
    }
    internal QualificationPerson? ReadQualificationPerson(FcsRecord? record)
    {
        var person = QualificationPerson.Parse(record?.Strings.GetValueOrDefault(QualificationIdentityFields.Person));
        return person is { } p && p.World == qualificationWorld && p.Number < qualificationNext ? p : null;
    }
    internal void RestoreQualificationIdentity(SaveGame save)
    {
        qualificationWorld = null;
        qualificationNext = 0;
        var strings = save.Camera.Record.Strings;
        if (!Guid.TryParseExact(strings.GetValueOrDefault(QualificationIdentityFields.World),"N",out var world) || world == Guid.Empty
            || !ulong.TryParse(strings.GetValueOrDefault(QualificationIdentityFields.Next),NumberStyles.None,CultureInfo.InvariantCulture,out var next) || next == 0) return;
        // A stale allocator watermark must not reissue an already stored person number.
        foreach (var c in save.Characters)
            if (QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person)) is { } p && p.World == world && p.Number >= next) return;
        qualificationWorld = world;
        qualificationNext = next;
    }
    internal void WriteQualificationIdentity(FcsRecord camera)
    {
        camera.Strings.Remove(QualificationIdentityFields.World);
        camera.Strings.Remove(QualificationIdentityFields.Next);
        if (qualificationWorld is not { } world) return;
        camera.Strings[QualificationIdentityFields.World] = world.ToString("N");
        camera.Strings[QualificationIdentityFields.Next] = qualificationNext.ToString(CultureInfo.InvariantCulture);
    }
    internal void WriteQualificationPerson(FcsRecord record, QualificationPerson? person)
    {
        record.Strings.Remove(QualificationIdentityFields.Person);
        if (person is { } p && p.World == qualificationWorld && p.Number > 0 && p.Number < qualificationNext)
            record.Strings[QualificationIdentityFields.Person] = p.ToString();
    }
}
