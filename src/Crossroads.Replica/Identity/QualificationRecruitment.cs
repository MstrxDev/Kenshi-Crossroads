// Qualification 2A only: provenance of a real saved-NPC -> player transition.
using Meitou.Data.Save;
using Meitou.Simulation.Factions; // v0.17.2 binding: SquadManagement moved namespace

namespace Meitou.Simulation.Saving;

internal sealed record QualificationRecruitment(QualificationPerson Person, SavedPlatoon Platoon, SavedMember Member,
    CharacterCold Cold, CharacterId Runtime, Hand Handle)
{
    static QualificationPerson? Key(SaveCharacter c) => QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person));

    // No mutation here: the caller has not changed squad, faction, save link or kit yet.
    internal static bool Prepare(World world, CharacterId id, CharacterCold cold, out QualificationRecruitment? witness)
    {
        witness = null;
        var saved = world.Saved;
        var members = saved?.Platoons.SelectMany(p => p.Members.Select(m => (Platoon: p, Member: m))).ToArray() ?? [];
        if (world.QualificationWorld is null && cold.QualificationPerson is null
            && cold.Save?.Source.GameState?.Strings.ContainsKey(QualificationIdentityFields.Person) != true) return true;
        if (cold.QualificationPerson is not { } person || person.World != world.QualificationWorld) return false;
        if (cold.Save is not { } link)
            return !members.Any(x => x.Member.Live == id || Key(x.Member.Source) == person)
                && saved?.QualificationSource?.Characters.Any(c => Key(c) == person) != true;
        var matches = members.Where(x => ReferenceEquals(x.Member.Source, link.Source)).ToArray();
        if (saved is null || matches.Length != 1) return false;
        var match = matches[0];
        var member = match.Member;
        if (member.Gone || member.Dead || member.Live != id || link.Slot != member.Slot || link.PlatoonName != match.Platoon.Name
            || !ReferenceEquals(saved.Handles.Character(link.Source.Handle), link.Source)
            || Key(link.Source) != person || members.Count(x => Key(x.Member.Source) == person) != 1
            || saved.QualificationSource?.Characters.Count(c => Key(c) == person) != 1
            || !world.Characters.TryResolveNext(id, out int slot) || !ReferenceEquals(world.Characters.Cold(slot), cold)
            || world.Squads.Find(cold.SquadId) is not { } squad || !squad.Members.Contains(id)
            || world.Platoons.Find(squad.PlatoonId)?.Saved != match.Platoon
            || saved.QualificationRecruitments.Any(w => w.Person == person)
            || Enumerable.Range(0, world.Characters.HighWater).Count(s => world.Characters.Next[s].Alive && world.Characters.Cold(s)?.QualificationPerson == person) != 1)
            return false;
        witness = new(person, match.Platoon, member, cold, id, link.Source.Handle);
        return true;
    }

    internal void Complete(World world)
    {
        // Detach from population membership, not from the save or the old-handle runtime alias.
        Platoon.Members.Remove(Member);
        Member.Live = CharacterId.None;
        world.Saved!.QualificationRecruitments.Add(this);
    }

    internal static void ValidatePending(World world)
    {
        if (world.Saved is not { } saved) return;
        for (int slot = 0; slot < world.Characters.HighWater; slot++)
            if (world.Characters.Previous[slot].Alive && world.Characters.Cold(slot) is { IsPlayer: true, Save: null, QualificationPerson: { } person } cold
                && saved.QualificationSource?.Characters.Any(c => Key(c) == person) == true
                && !saved.QualificationRecruitments.Any(w => w.Person == person && ReferenceEquals(w.Cold, cold)))
                throw new InvalidOperationException("Player affiliation lost its saved recruitment provenance.");
        foreach (var member in saved.Platoons.SelectMany(p => p.Members))
            if (!member.Live.IsNone && world.Characters.IsAlive(member.Live)
                && world.Characters.Cold(member.Live.Slot) is { QualificationPerson: not null } cold
                && (cold.IsPlayer || cold.Faction == saved.PlayerFaction))
                throw new InvalidOperationException("Recruitment migration has no completed source witness.");
        foreach (var w in saved.QualificationRecruitments)
            if (!world.Characters.IsAlive(w.Runtime) || !ReferenceEquals(world.Characters.Cold(w.Runtime.Slot), w.Cold)
                || w.Cold.QualificationPerson != w.Person || w.Person.World != world.QualificationWorld || !w.Cold.IsPlayer
                || w.Cold.Save is not null || w.Platoon.Members.Contains(w.Member) || !w.Member.Live.IsNone
                || w.Member.Source.Handle != w.Handle || Key(w.Member.Source) != w.Person
                || world.Squads.Find(w.Cold.SquadId) is not { } squad || !squad.Members.Contains(w.Runtime)
                || !SquadManagement.PlayerSquads(world).Contains(squad)
                || saved.CharacterOf(w.Handle) != w.Runtime)
                throw new InvalidOperationException("Recruitment migration witness is incomplete or stale.");
    }

    internal static Dictionary<Hand, Hand> Reconcile(SaveBuilder builder, World world, Dictionary<CharacterId, SaveCharacter> written)
    {
        var redirects = new Dictionary<Hand, Hand>();
        foreach (var w in world.Saved?.QualificationRecruitments ?? [])
        {
            var sources = builder.Game.Characters.Where(c => c.Handle == w.Handle).ToArray();
            if (sources.Length != 1 || sources[0].Platoon.Name != w.Platoon.Name || Key(sources[0]) != w.Person
                || !written.TryGetValue(w.Runtime, out var destination) || Key(destination) != w.Person
                || ReferenceEquals(sources[0], destination) || destination.Handle == w.Handle
                || builder.Game.Characters.Count(c => Key(c) == w.Person) != 2
                || builder.Game.Characters.Count(c => c.Handle == destination.Handle) != 1)
                throw new InvalidOperationException("Recruitment source/destination claims cannot be reconciled.");
            redirects.Add(w.Handle, destination.Handle);
            builder.RemoveCharacter(sources[0].Platoon, sources[0]);
        }
        return redirects;
    }

    internal static void Finish(SaveGame game, World world, Dictionary<Hand, Hand> redirects)
    {
        if (redirects.Count == 0) return;
        // The pin preserves native redirect records but does not interpret their history semantics.
        if (game.Redirect is { } history && Hand.Prefixes(history).Any(prefix => redirects.ContainsKey(Hand.Read(history, prefix))))
            throw new InvalidOperationException("Existing native redirect history needs separate migration qualification.");
        foreach (var (_, file) in game.AllFiles())
            foreach (var record in file.Records)
                foreach (var prefix in Hand.Prefixes(record).ToArray())
                {
                    var handle = Hand.Read(record, prefix);
                    if (redirects.Keys.Any(old => old.Type == handle.Type && old.C == handle.C && old.I == handle.I)
                        && !Hand.IsComplete(record, prefix))
                        throw new InvalidOperationException("Incomplete native handle at recruitment migration.");
                    if (redirects.TryGetValue(handle, out var target)) target.Write(record, prefix);
                }
        foreach (var w in world.Saved!.QualificationRecruitments)
            if (game.Characters.Count(c => Key(c) == w.Person) != 1 || game.Characters.Any(c => c.Handle == w.Handle))
                throw new InvalidOperationException("Recruitment capture did not produce one authoritative person.");
    }
}
