using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Content.Server._Mono.Drone.Components;
using Content.Server._Mono.Radar;
using Content.Server._NF.Bank;
using Content.Server._WG.BankLedger;
using Content.Server._WG.Contracts;
using Content.Server._WG.Encounters.Systems;
using Content.Server._WG.Lattice;
using Content.Server._WG.Newbie;
using Content.Server._WG.ShipAdmin;
using Content.Server._WG.TradeGoods.Components;
using Content.Server._WG.VgContracts;
using Content.Server.Administration.Logs;
using Content.Server.CrewManifest;
using Content.Server.GameTicking;
using Content.Server.NPC.Pathfinding;
using Content.Server.Radio.EntitySystems;
using Content.Server.Shuttles.Systems;
using Content.Shared._Mono.Detection;
using Content.Shared._Mono.Ships.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._WG.BankLedger;
using Content.Shared._WG.Lattice;
using Content.Shared._WG.Newbie;
using Content.Shared._WG.SearchDrone;
using Content.Shared._WG.ShipAccess;
using Content.Shared.CCVar;
using Content.Shared.Damage;
using Content.Shared.Database;
using Content.Shared.Doors.Components;
using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Content.Shared.Maps;
using Content.Shared.Mind;
using Content.Shared.Physics;
using Content.Shared.Popups;
using Content.Shared.Projectiles;
using Content.Shared.Shuttles.Components;
using Content.Shared.Station.Components;
using Content.Shared.UserInterface;
using Content.Shared.Weapons.Hitscan.Components;
using Content.Shared.Weapons.Hitscan.Events;
using Robust.Server.GameObjects;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._WG.SearchDrone;

/// <summary>
/// The Viper Group's search drones. A Viper buys one at a console, already set to a ship or a person, and launches it in
/// open space. It flies between random spots, scans the ships it senses and reports where it saw its target. The drones,
/// their toggles and the sightings belong to the Group, so every console shows the same ones.
/// </summary>
public sealed partial class WGSearchDroneSystem : EntitySystem
{
    [Dependency] private IAdminLogManager _adminLog = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private DetectionSystem _detection = default!;
    [Dependency] private DockingSystem _docking = default!;
    [Dependency] private WGPlayerShipSystem _flown = default!;
    [Dependency] private WGContractSystem _holders = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private WGLatticeSystem _lattice = default!;
    [Dependency] private WGBankLedgerSystem _ledger = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private CrewManifestSystem _manifest = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private WGNewbieTagSystem _newbie = default!;
    [Dependency] private PathfindingSystem _pathfinding = default!;
    [Dependency] private PhysicsSystem _physics = default!;
    [Dependency] private ISharedPlayerManager _players = default!;
    [Dependency] private SharedPointLightSystem _light = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private RadioSystem _radio = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private WGShipAdminSystem _ships = default!;
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private ViewSubscriberSystem _views = default!;
    [Dependency] private WGVgContractSystem _vipers = default!;

    /// <summary>How many drones the Group may own at once, launched or not.</summary>
    public const int MaxDrones = 4;

    /// <summary>How many sightings the consoles keep.</summary>
    public const int MaxSightings = 20;

    /// <summary>The outermost band a drone flies in, Dissonance.</summary>
    public const int LastBand = 2;

    /// <summary>How far out a drone that stays central goes.</summary>
    public const float CentralRange = 25000f;

    /// <summary>How far out the spots a drone flies to are picked, before the bands rule them out.</summary>
    private const float SectorRange = 50000f;

    /// <summary>Past the outer edge of Dissonance all round, which isn't a perfect circle.</summary>
    private const float OuterLimit = 55000f;

    /// <summary>How far a drone keeps from a station's hull.</summary>
    private const float StationMargin = 150f;

    /// <summary>How far a drone keeps from any other hull, and how many seconds before one it turns aside.</summary>
    private const float HullMargin = 5f;
    private const float LookAhead = 0.35f;

    /// <summary>The width of the square round a drone in which it looks for hulls to turn aside for.</summary>
    private const float HullsNear = 400f;

    /// <summary>What a tile costs on the way out of a hull. A shut door is only on it if there is no open way.</summary>
    private const float OpenTile = 1f;
    private const float ShutDoor = 10000f;

    /// <summary>The width of the square round a drone caught in a wall in which it comes free.</summary>
    private const float WallReach = 10f;

    /// <summary>What stops a drone inside a ship: walls, windows and shut doors, but no furniture.</summary>
    private const int Walls = (int) CollisionGroup.FlyingMobMask;

    /// <summary>How near a spot counts as reached.</summary>
    private const float Arrived = 100f;

    /// <summary>How far inside its scanning range a drone comes, so a drifting ship doesn't slip out of it.</summary>
    private const float ScanSlack = 20f;

    private static readonly TimeSpan FlightStep = TimeSpan.FromSeconds(0.25);
    private static readonly TimeSpan SenseStep = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ChartStep = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RepairStep = TimeSpan.FromSeconds(1);

    /// <summary>How long a drone shut in a hull waits before it looks for another way out. The door it waits at it watches all the time.</summary>
    private static readonly TimeSpan WayOutStep = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Marks a ship scanned without the target aboard. It is left alone for good, unless the person looked for boards it.
    /// </summary>
    private static readonly TimeSpan WrongShip = TimeSpan.MaxValue;

    /// <summary>How often an open console hears of new targets.</summary>
    private static readonly TimeSpan TargetStep = TimeSpan.FromSeconds(10);

    /// <summary>The least time between two requests of one kind from one viewer, and between two toggles.</summary>
    private static readonly TimeSpan RequestGap = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan ToggleGap = TimeSpan.FromSeconds(0.1);

    /// <summary>The same for turning the camera on from another map, as every ship on the drone's map is then sent anew.</summary>
    private static readonly TimeSpan FarCameraGap = TimeSpan.FromSeconds(5);

    /// <summary>The tiles round a console a drone may be delivered to, nearest first.</summary>
    private static readonly Vector2i[] Beside =
    {
        new(0, -1), new(1, 0), new(-1, 0), new(0, 1), new(1, -1), new(-1, -1), new(1, 1), new(-1, 1),
    };

    /// <summary>The ways past a hull, from straight on to straight back.</summary>
    private static readonly Angle[] Turns = Enumerable.Range(-17, 36).OrderBy(Math.Abs).Select(i => Angle.FromDegrees(i * 10)).ToArray();

    /// <summary>The ways it may flee, from straight away from the shot. Off to a side first, out of the line of fire.</summary>
    private static readonly Angle[] FleeTurns =
        new[] { 45, -45, 0, 90, -90, 135, -135, 180 }.Select(degrees => Angle.FromDegrees(degrees)).ToArray();

    private readonly List<Drone> _drones = new();
    private readonly List<(int Drone, WGSearchDroneSighting Sighting)> _sightings = new();
    private int _nextId = 1;

    /// <summary>
    /// The ships players fly, the stations, and the circles round those that drones keep out of. Redrawn every few seconds
    /// while a drone flies.
    /// </summary>
    private readonly List<EntityUid> _shipChart = new();
    private readonly List<Entity<MapGridComponent>> _stations = new();
    private readonly List<(EntityUid Map, Vector2 Centre, float Radius)> _stationChart = new();

    /// <summary>The grids that may be ships or stations, filled anew each time.</summary>
    private readonly HashSet<EntityUid> _hulls = new();

    /// <summary>What floats near a drone, and the hulls round it, filled anew for each look.</summary>
    private readonly HashSet<EntityUid> _near = new();
    private List<Entity<MapGridComponent>> _around = new();

    /// <summary>Who has a drone's camera on, at which console.</summary>
    private readonly Dictionary<EntityUid, (EntityUid Console, ICommonSession Session, EntityUid Drone)> _watchers = new();

    private readonly Dictionary<(EntityUid User, Type Kind), TimeSpan> _requests = new();
    private TimeSpan _nextFlight;
    private TimeSpan _nextSense;
    private TimeSpan _nextChart;
    private TimeSpan _nextRepair;
    private TimeSpan _nextTargets;

    /// <summary>A ship or a person a drone can be set to find, and whether the sector map shows it already.</summary>
    private sealed record Known(string Name, EntityUid Uid, bool Lit);

    /// <summary>One drone the Group owns, from the counter until it is destroyed.</summary>
    private sealed class Drone
    {
        public int Id;
        public EntProtoId Packed;

        /// <summary>The packed drone, then the flying one.</summary>
        public EntityUid Entity;
        public bool Launched;
        public WGSearchDroneOptions Options;

        /// <summary>The ship it looks for, or the body of the person.</summary>
        public EntityUid Wanted;
        public string Target = string.Empty;
        public bool Person;

        public Vector2 Goal;

        /// <summary>The ship it is after, how long it has scanned it, and when it gives up on the ship or the spot.</summary>
        public EntityUid? Contact;
        public TimeSpan Scanned;
        public TimeSpan GiveUp;

        /// <summary>Set while it shadows its target.</summary>
        public TimeSpan? ShadowUntil;
        public TimeSpan NextReport;

        /// <summary>Where it was shot at from, until its next step.</summary>
        public Vector2? Threat;

        /// <summary>Set until it is clear of a shot. It looks at no ships meanwhile.</summary>
        public bool Fleeing;

        /// <summary>The hull it has got into, the tiles that lead out of it, when it may look for others, and the spot it heads for now.</summary>
        public EntityUid? Hull;
        public List<Vector2i> WayOut = new();
        public TimeSpan NextWayOut;
        public Vector2 Aim;

        /// <summary>Ships it leaves alone, and until when.</summary>
        public readonly Dictionary<EntityUid, TimeSpan> Ignored = new();

        public bool Has(WGSearchDroneOptions option) => (Options & option) != 0;

        /// <summary>Whether it is in flight and not paused.</summary>
        public bool Active => Launched && !Has(WGSearchDroneOptions.Pause);

        public bool Central => Has(WGSearchDroneOptions.StayCentral);

        /// <summary>Shadowing and fleeing put quiet flight on hold.</summary>
        public bool Quiet => Has(WGSearchDroneOptions.QuietFlight) && ShadowUntil == null && !Fleeing;
    }

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, ActivatableUIOpenAttemptEvent>(OnOpenAttempt);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, BoundUserInterfaceMessageAttempt>(OnMessageAttempt);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, BoundUIOpenedEvent>(OnOpened);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, BoundUIClosedEvent>(OnClosed);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, WGSearchDroneRefreshMessage>(OnRefresh);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, WGSearchDroneBuyMessage>(OnBuy);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, WGSearchDroneOptionMessage>(OnOption);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, WGSearchDroneCameraMessage>(OnCamera);
        SubscribeLocalEvent<WGSearchDroneConsoleComponent, WGSearchDroneDestroyMessage>(OnDestroy);
        SubscribeLocalEvent<WGSearchDronePackedComponent, ActivateInWorldEvent>(OnActivate);
        SubscribeLocalEvent<WGSearchDronePackedComponent, EntityTerminatingEvent>(OnPackedGone);
        SubscribeLocalEvent<WGSearchDroneComponent, EntityTerminatingEvent>(OnFlyingGone);
        SubscribeLocalEvent<WGSearchDroneComponent, DamageChangedEvent>(OnDamaged);
        SubscribeLocalEvent<WGSearchDroneComponent, ContainerGettingInsertedAttemptEvent>(OnInsertAttempt);
        SubscribeLocalEvent<WGSearchDroneComponent, PreventCollideEvent>(OnPreventCollide);
        SubscribeLocalEvent<HitscanAmmoComponent, HitscanRaycastFiredEvent>(OnBeam);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnCleanup);
    }

    private void OnCleanup(RoundRestartCleanupEvent args)
    {
        _drones.Clear();
        _sightings.Clear();
        _shipChart.Clear();
        _stations.Clear();
        _stationChart.Clear();
        _requests.Clear();
        _watchers.Clear();
        _nextId = 1;
        _nextFlight = _nextSense = _nextChart = _nextRepair = _nextTargets = TimeSpan.Zero;
    }

    // The console: who may use it, what it shows, buying, the toggles and destroying.

    private void OnOpenAttempt(Entity<WGSearchDroneConsoleComponent> ent, ref ActivatableUIOpenAttemptEvent args)
    {
        if (args.Cancelled || _vipers.IsViper(args.User))
            return;

        args.Cancel();
        _popup.PopupEntity(Loc.GetString("wg-search-drone-error-not-viper"), ent, args.User);
    }

    /// <summary>Lets only Vipers' messages through to the console, so nothing below has to ask who sent one.</summary>
    private void OnMessageAttempt(Entity<WGSearchDroneConsoleComponent> ent, ref BoundUserInterfaceMessageAttempt args)
    {
        if (args.UiKey is WGSearchDroneUiKey.Key && !_vipers.IsViper(args.Actor))
            args.Cancel();
    }

    private void OnOpened(Entity<WGSearchDroneConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (args.UiKey is WGSearchDroneUiKey.Key)
            Send(ent, args.Actor, TooSoon(args.Actor, typeof(BoundUIOpenedEvent), ToggleGap) ? null : Ships());
    }

    /// <summary>The window asks once it is open, in case what was sent as it opened came before it.</summary>
    private void OnRefresh(Entity<WGSearchDroneConsoleComponent> ent, ref WGSearchDroneRefreshMessage args)
    {
        if (!TooSoon(args.Actor, args.GetType(), RequestGap))
            Send(ent, args.Actor, Ships());
    }

    private void OnBuy(Entity<WGSearchDroneConsoleComponent> ent, ref WGSearchDroneBuyMessage args)
    {
        if (TooSoon(args.Actor, args.GetType(), RequestGap))
            return;

        if (Buy(ent, args.Actor, args.Drone, args.Target, args.Person) is { } refusal)
            _popup.PopupEntity(refusal, ent, args.Actor);

        PushAll();
    }

    /// <summary>Whether a viewer sent a request of the same kind only a moment ago. A double click buys one drone.</summary>
    private bool TooSoon(EntityUid user, Type kind, TimeSpan gap)
    {
        var now = _timing.CurTime;
        if (_requests.TryGetValue((user, kind), out var last) && now < last + gap)
            return true;

        _requests[(user, kind)] = now;
        return false;
    }

    /// <summary>
    /// Sells someone a drone set to a target and puts it beside the console. Returns why it was refused, or null. No
    /// money is taken for a refusal.
    /// </summary>
    public string? Buy(Entity<WGSearchDroneConsoleComponent> console, EntityUid user, EntProtoId packed, string target, bool person)
    {
        if (!console.Comp.Drones.Contains(packed) || !TryGoods(packed, out var goods))
            return Loc.GetString("wg-search-drone-error-unavailable");

        if (_drones.Count >= MaxDrones)
            return Loc.GetString("wg-search-drone-error-full", ("max", MaxDrones));

        var known = person ? People(user) : Ships();
        if (string.IsNullOrEmpty(target) || !known.TryGetValue(target, out var found) || found == null)
            return Loc.GetString("wg-search-drone-error-no-target");

        if (FreeTile(console) is not { } spot)
            return Loc.GetString("wg-search-drone-error-no-room");

        var name = _proto.Index(packed).Name;
        using (_ledger.Reason(WGBankLedgerKind.Purchase, name))
        {
            if (!_bank.TryBankWithdraw(user, goods.Price))
                return Loc.GetString("wg-search-drone-error-no-funds");
        }

        var drone = new Drone
        {
            Id = _nextId++,
            Packed = packed,
            Entity = SpawnAtPosition(packed, spot),
            Wanted = found.Uid,
            Target = found.Name,
            Person = person,
        };
        _drones.Add(drone);
        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"{ToPrettyString(user):player} bought {ToPrettyString(drone.Entity)} for {goods.Price} to find {ToPrettyString(found.Uid):target}");
        return null;
    }

    private bool TryGoods(EntProtoId packed, [NotNullWhen(true)] out WGSearchDronePackedComponent? goods)
    {
        return _proto.Index(packed).TryComp(out goods, Factory);
    }

    /// <summary>A clear tile beside the console, within its reach.</summary>
    private EntityCoordinates? FreeTile(EntityUid console)
    {
        var xform = Transform(console);
        if (xform.GridUid is not { } grid || !TryComp<MapGridComponent>(grid, out var map))
            return null;

        var at = _map.TileIndicesFor(grid, map, xform.Coordinates);
        foreach (var offset in Beside)
        {
            if (!_map.TryGetTileRef(grid, map, at + offset, out var tile) || _turf.IsSpace(tile)
                || _turf.IsTileBlocked(tile, CollisionGroup.MobMask))
                continue;

            var spot = _map.GridTileToLocal(grid, map, at + offset);
            if (_interaction.InRangeUnobstructed(console, spot))
                return spot;
        }

        return null;
    }

    private void OnOption(Entity<WGSearchDroneConsoleComponent> ent, ref WGSearchDroneOptionMessage args)
    {
        if (TooSoon(args.Actor, args.GetType(), ToggleGap))
        {
            // So the window shows the toggle as it still is.
            Send(ent, args.Actor, null);
            return;
        }

        if (!SetOption(args.Id, args.Option, args.On))
            return;

        _adminLog.Add(LogType.Action, LogImpact.Low,
            $"{ToPrettyString(args.Actor):player} set {args.Option} to {args.On} on search drone #{args.Id}");
    }

    /// <summary>Turns one toggle of a drone on or off. False when the drone is gone, or was set that way already.</summary>
    public bool SetOption(int id, WGSearchDroneOptions option, bool on)
    {
        if (option == WGSearchDroneOptions.None || !Enum.IsDefined(option) || _drones.Find(d => d.Id == id) is not { } drone
            || drone.Has(option) == on)
            return false;

        drone.Options = on ? drone.Options | option : drone.Options & ~option;

        switch (option)
        {
            // It heads for a new spot, since the old one may lie outside the middle.
            case WGSearchDroneOptions.StayCentral when drone.Contact == null && !drone.Fleeing:
                drone.GiveUp = TimeSpan.Zero;
                break;
            // It ends its shadowing with the next step.
            case WGSearchDroneOptions.Shadow when !on && drone.ShadowUntil != null:
                drone.ShadowUntil = _timing.CurTime;
                break;
            // A drone that stops loses what it was after and heads for a new spot later. One that starts again forgets the
            // shots fired meanwhile.
            case WGSearchDroneOptions.Pause:
                if (drone.Contact != null || drone.Fleeing)
                    drone.GiveUp = TimeSpan.Zero;
                if (drone.ShadowUntil != null && TryComp<WGSearchDroneComponent>(drone.Entity, out var comp))
                    Leave(drone, comp, _timing.CurTime);
                drone.Contact = null;
                drone.Threat = null;
                drone.Fleeing = false;
                drone.Hull = null;
                break;
        }

        Apply(drone);
        PushAll();
        return true;
    }

    // The camera. It is on only for a viewer who has the console open, since the server sends them all that is near the drone.

    private void OnCamera(Entity<WGSearchDroneConsoleComponent> ent, ref WGSearchDroneCameraMessage args)
    {
        var id = args.Id;
        var on = _watchers.TryGetValue(args.Actor, out var watcher) && _drones.Exists(d => d.Entity == watcher.Drone);
        var far = !on && _drones.Find(d => d.Id == id) is { } drone && Transform(drone.Entity).MapID != Transform(args.Actor).MapID;
        if (TooSoon(args.Actor, args.GetType(), far ? FarCameraGap : ToggleGap))
        {
            // So the window shows whether it is on.
            Send(ent, args.Actor, null);
            return;
        }

        Watch(ent, args.Actor, id);

        // It may have been on at another console, whose window is told too.
        PushAll();
    }

    /// <summary>Turns a drone's camera on for a viewer, in place of the one they had on. Only a drone in flight has a view.</summary>
    private void Watch(EntityUid console, EntityUid viewer, int? id)
    {
        StopWatching(viewer);
        if (_drones.Find(d => d.Id == id) is not { Launched: true } drone || !TryComp<ActorComponent>(viewer, out var actor))
            return;

        _views.AddViewSubscriber(drone.Entity, actor.PlayerSession);
        _watchers[viewer] = (console, actor.PlayerSession, drone.Entity);
    }

    private void StopWatching(EntityUid viewer)
    {
        if (_watchers.Remove(viewer, out var watcher))
            _views.RemoveViewSubscriber(watcher.Drone, watcher.Session);
    }

    private void OnClosed(Entity<WGSearchDroneConsoleComponent> ent, ref BoundUIClosedEvent args)
    {
        if (args.UiKey is WGSearchDroneUiKey.Key && _watchers.TryGetValue(args.Actor, out var watcher) && watcher.Console == ent.Owner)
            StopWatching(args.Actor);
    }

    /// <summary>Turns the camera off for those no longer at the console. One who left their body still has it open.</summary>
    private void DropAbsentWatchers()
    {
        foreach (var (viewer, watcher) in _watchers.ToArray())
        {
            if (watcher.Session.AttachedEntity != viewer || !_ui.IsUiOpen(watcher.Console, WGSearchDroneUiKey.Key, viewer))
                StopWatching(viewer);
        }
    }

    /// <summary>The drone whose camera a viewer has on at a console.</summary>
    private NetEntity? Watched(EntityUid console, EntityUid viewer)
    {
        return _watchers.TryGetValue(viewer, out var watcher) && watcher.Console == console && _drones.Exists(d => d.Entity == watcher.Drone)
            ? GetNetEntity(watcher.Drone)
            : null;
    }

    private void OnDestroy(Entity<WGSearchDroneConsoleComponent> ent, ref WGSearchDroneDestroyMessage args)
    {
        var id = args.Id;
        if (_drones.Find(d => d.Id == id) is not { } drone)
            return;

        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"{ToPrettyString(args.Actor):player} destroyed {ToPrettyString(drone.Entity)}, set to find {drone.Target}");
        Destroy(drone);
    }

    /// <summary>Ends a drone wherever it is and frees its place.</summary>
    private void Destroy(Drone drone)
    {
        _drones.Remove(drone);
        QueueDel(drone.Entity);
        PushAll();
    }

    private void OnPackedGone(Entity<WGSearchDronePackedComponent> ent, ref EntityTerminatingEvent args) => OnGone(ent);

    private void OnFlyingGone(Entity<WGSearchDroneComponent> ent, ref EntityTerminatingEvent args) => OnGone(ent);

    /// <summary>
    /// A drone shot down, broken or otherwise lost frees its place too. One lost in flight leaves word of where it was.
    /// </summary>
    private void OnGone(EntityUid uid)
    {
        if (_drones.Find(d => d.Entity == uid) is not { } drone)
            return;

        _drones.Remove(drone);
        var name = _proto.Index(drone.Packed).Name;
        var target = TargetName(drone);
        if (drone.Launched)
        {
            var place = _transform.GetWorldPosition(uid).Rounded();
            Keep(drone, new WGSearchDroneSighting(_ticker.RoundDuration(), drone.Packed, target, null, place, true));
            Call(drone, Loc.GetString("wg-search-drone-lost-at", ("drone", name), ("target", target), ("x", (int) place.X), ("y", (int) place.Y)));
        }
        else
        {
            Call(drone, Loc.GetString("wg-search-drone-lost", ("drone", name), ("target", target)));
        }

        PushAll();
    }

    /// <summary>Brings every open console up to date, with the list of targets too if asked.</summary>
    private void PushAll(bool targets = false)
    {
        // Listed once for all viewers, and only if there are any.
        Dictionary<string, Known?>? ships = null;
        var consoles = EntityQueryEnumerator<WGSearchDroneConsoleComponent>();
        while (consoles.MoveNext(out var uid, out var console))
        {
            foreach (var actor in _ui.GetActors(uid, WGSearchDroneUiKey.Key).ToList())
            {
                Send((uid, console), actor, targets ? ships ??= Ships() : null);
            }
        }
    }

    /// <summary>Shows a viewer the console as it is now, with the list of targets if it is given the ships for it.</summary>
    private void Send(Entity<WGSearchDroneConsoleComponent> ent, EntityUid user, Dictionary<string, Known?>? ships)
    {
        if (ships != null)
            _ui.ServerSendUiMessage(ent.Owner, WGSearchDroneUiKey.Key, new WGSearchDroneTargetsMessage(Targets(user, ships)), user);

        int? balance = _bank.TryGetBalance(user, out var funds) ? funds : null;
        _ui.ServerSendUiMessage(ent.Owner, WGSearchDroneUiKey.Key,
            new WGSearchDroneStateMessage(Offers(ent), Rows(), Sightings(), MaxDrones, balance, Watched(ent, user)), user);
    }

    /// <summary>What a console sells, with the numbers that set the drones apart.</summary>
    public List<WGSearchDroneOffer> Offers(WGSearchDroneConsoleComponent console)
    {
        var offers = new List<WGSearchDroneOffer>();
        foreach (var packed in console.Drones)
        {
            if (!TryGoods(packed, out var goods))
                continue;

            var flying = _proto.Index(goods.Flying);
            if (!flying.TryComp<WGSearchDroneComponent>(out var flight, Factory))
                continue;

            // It senses as well as a ship does if its prototype sets nothing.
            var sensors = flying.TryComp<DetectionRangeMultiplierComponent>(out var range, Factory) ? range.InfraredMultiplier : 1f;
            offers.Add(new WGSearchDroneOffer(packed, goods.Price, flight.Speed, sensors));
        }

        return offers;
    }

    /// <summary>Every drone the Group owns, oldest first.</summary>
    public List<WGSearchDroneRow> Rows()
    {
        return _drones.ConvertAll(d => new WGSearchDroneRow(d.Id, d.Packed, TargetName(d), Status(d), d.Options,
            d.Launched ? GetNetEntity(d.Entity) : null));
    }

    /// <summary>The name a drone's target had when it was bought. A ship renamed since then shows its new name too.</summary>
    private string TargetName(Drone drone)
    {
        if (drone.Person || TerminatingOrDeleted(drone.Wanted) || Name(drone.Wanted) == drone.Target)
            return drone.Target;

        return Loc.GetString("wg-search-drone-renamed", ("old", drone.Target), ("new", Name(drone.Wanted)));
    }

    private WGSearchDroneStatus Status(Drone drone)
    {
        if (TerminatingOrDeleted(drone.Wanted))
            return WGSearchDroneStatus.Gone;

        if (!drone.Launched)
            return WGSearchDroneStatus.Waiting;

        return drone.Active ? WGSearchDroneStatus.Flying : WGSearchDroneStatus.Paused;
    }

    /// <summary>The latest sightings, newest first.</summary>
    public List<WGSearchDroneSighting> Sightings() => _sightings.ConvertAll(s => s.Sighting);

    /// <summary>The packed drone, or the flying one, behind a row.</summary>
    public EntityUid? EntityOf(int id) => _drones.Find(d => d.Id == id)?.Entity;

    // What a drone can be set to find. A name two targets share is left out, as in V.NET.

    /// <summary>Everything a viewer can set a drone to find, by name.</summary>
    public List<WGSearchDroneTarget> Targets(EntityUid viewer) => Targets(viewer, Ships());

    private List<WGSearchDroneTarget> Targets(EntityUid viewer, Dictionary<string, Known?> ships)
    {
        var targets = new List<WGSearchDroneTarget>();
        foreach (var (name, ship) in ships)
        {
            if (ship != null)
                targets.Add(new WGSearchDroneTarget(name, false, ship.Lit));
        }

        foreach (var (name, person) in People(viewer))
        {
            if (person != null)
                targets.Add(new WGSearchDroneTarget(name, true, false));
        }

        targets.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return targets;
    }

    /// <summary>Every ship players fly, by name, and whether the sector map shows it already.</summary>
    private Dictionary<string, Known?> Ships()
    {
        var ships = new Dictionary<string, Known?>(StringComparer.OrdinalIgnoreCase);
        foreach (var grid in Hulls())
        {
            if (!TerminatingOrDeleted(grid) && PlayerShip(grid) && !HasComp<WGNewbieShipComponent>(grid))
                Add(ships, Name(grid), grid, Lit(grid));
        }

        return ships;
    }

    /// <summary>
    /// Everyone on the crew manifest by name, which leaves out ghosts and those who have left the game. New players and
    /// the viewer are left out too. The name is the body's, as the manifest's is, since a role can have a name of its own.
    /// </summary>
    private Dictionary<string, Known?> People(EntityUid viewer)
    {
        var people = new Dictionary<string, Known?>(StringComparer.OrdinalIgnoreCase);
        if (!_cfg.GetCVar(CCVars.CrewManifestUnsecure) || _manifest.GetCrewManifest() is not { } manifest)
            return people;

        var listed = manifest.Entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var minds = EntityQueryEnumerator<MindComponent>();
        while (minds.MoveNext(out _, out var mind))
        {
            if (mind.UserId is not { } user || mind.OwnedEntity is not { } body || body == viewer
                || _holders.HolderOf(body) == null || !listed.Contains(Name(body)) || IsNew(user))
                continue;

            Add(people, Name(body), body, false);
        }

        return people;
    }

    /// <summary>Whether a player is new, or may be, since their playtime isn't known.</summary>
    private bool IsNew(NetUserId user)
    {
        return !_players.TryGetSessionById(user, out var session) || !_newbie.TryGetTagged(session, out var tagged) || tagged;
    }

    private static void Add(Dictionary<string, Known?> known, string name, EntityUid uid, bool lit)
    {
        if (!known.TryAdd(name, new Known(name, uid, lit)))
            known[name] = null;
    }

    /// <summary>
    /// Every grid that carries something of what <see cref="WGShipAdminSystem"/> tells a ship or a station by. The rocks and
    /// wrecks, most of the sector's grids, have none of it and aren't looked at.
    /// </summary>
    private HashSet<EntityUid> Hulls()
    {
        _hulls.Clear();
        Collect<ShuttleDeedComponent>();
        Collect<ShipOwnershipComponent>();
        Collect<WGShipAccessComponent>();
        Collect<VesselComponent>();
        Collect<StationMemberComponent>();
        Collect<WGTradeStationComponent>();
        return _hulls;
    }

    private void Collect<T>() where T : IComponent
    {
        var grids = EntityQueryEnumerator<T, MapGridComponent>();
        while (grids.MoveNext(out var uid, out _, out _))
        {
            _hulls.Add(uid);
        }
    }

    /// <summary>Whether a grid is a ship a player flies, not a station, a wild drone or an encounter's ship.</summary>
    private bool PlayerShip(EntityUid grid)
    {
        return _ships.IsPlayerShip(grid) && _flown.IsPlayerShip(grid) && !HasComp<HostileDroneGridComponent>(grid);
    }

    private bool Dark(EntityUid grid) => Hides(grid, IFFFlags.HideLabel);

    /// <summary>Whether the sector map names a ship: nothing on it is hidden, and it is in the sector.</summary>
    private bool Lit(EntityUid grid)
    {
        return !Hides(grid, IFFFlags.HideLabel | IFFFlags.HideLabelAlways | IFFFlags.Hide)
            && HasComp<WGLatticeFieldComponent>(Transform(grid).MapUid);
    }

    private bool Hides(EntityUid grid, IFFFlags flags)
    {
        return TryComp<IFFComponent>(grid, out var iff) && (iff.Flags & flags) != 0;
    }

    // Launching.

    private void OnActivate(Entity<WGSearchDronePackedComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled || !args.Complex)
            return;

        args.Handled = true;
        if (Launch(ent, args.User) is { } refusal)
            _popup.PopupEntity(refusal, args.User, args.User);
    }

    /// <summary>Launches a packed drone from where it floats. Returns why it was refused, or null.</summary>
    public string? Launch(Entity<WGSearchDronePackedComponent> packed, EntityUid user)
    {
        if (!_vipers.IsViper(user))
            return Loc.GetString("wg-search-drone-error-not-viper");

        if (_drones.Find(d => d.Entity == packed.Owner) is not { } drone)
            return Loc.GetString("wg-search-drone-error-not-set");

        var xform = Transform(packed);
        if (xform.GridUid != null || xform.MapUid is not { } map || xform.ParentUid != map || !HasComp<WGLatticeFieldComponent>(map))
            return Loc.GetString("wg-search-drone-error-not-space");

        var at = _transform.GetWorldPosition(xform);
        if (!InDissonance(map, at))
            return Loc.GetString("wg-search-drone-error-too-far");

        drone.Entity = SpawnAtPosition(packed.Comp.Flying, new EntityCoordinates(map, at));
        drone.Launched = true;
        QueueDel(packed);
        Apply(drone);
        Chart();
        Wander(drone, map, at);
        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"{ToPrettyString(user):player} launched {ToPrettyString(drone.Entity)} to find {ToPrettyString(drone.Wanted):target}");
        _popup.PopupEntity(Loc.GetString("wg-search-drone-launched", ("target", TargetName(drone))), user, user);
        PushAll();
        return null;
    }

    /// <summary>Puts the toggles into effect on a flying drone.</summary>
    private void Apply(Drone drone)
    {
        if (!TryComp<WGSearchDroneComponent>(drone.Entity, out var comp))
            return;

        var paused = drone.Has(WGSearchDroneOptions.Pause);
        _appearance.SetData(drone.Entity, WGSearchDroneVisuals.Running, !paused);
        _light.SetEnabled(drone.Entity, !paused);
        if (paused)
            _physics.SetLinearVelocity(drone.Entity, Vector2.Zero);

        EnsureComp<RadarBlipComponent>(drone.Entity).MaxDistance = drone.Quiet ? comp.QuietRadarRange : comp.RadarRange;
    }

    /// <summary>A launched drone can't be put into anything, not by a mech's clamp either.</summary>
    private void OnInsertAttempt(Entity<WGSearchDroneComponent> ent, ref ContainerGettingInsertedAttemptEvent args)
    {
        args.Cancel();
    }

    /// <summary>A ship only shoves it, so what is built into one and isn't solid, such as a thruster's flame or a belt, passes it by.</summary>
    private void OnPreventCollide(Entity<WGSearchDroneComponent> ent, ref PreventCollideEvent args)
    {
        args.Cancelled |= !args.OtherFixture.Hard && args.OtherBody.BodyType == BodyType.Static;
    }

    /// <summary>Puts a drone that an admin set down on a hull back in open space, or the ship would carry it off.</summary>
    private void Detach(Drone drone)
    {
        if (!drone.Launched || Transform(drone.Entity) is not { MapUid: { } map } xform || xform.ParentUid == map)
            return;

        _transform.SetCoordinates(drone.Entity, new EntityCoordinates(map, _transform.GetWorldPosition(xform)));
    }

    // Being shot at. Whoever fires, a hit does damage, and a shot close by drives a drone off.

    private void OnDamaged(Entity<WGSearchDroneComponent> ent, ref DamageChangedEvent args)
    {
        if (!args.DamageIncreased || _drones.Find(d => d.Entity == ent.Owner) is not { } drone)
            return;

        // A blast has no origin, and it flees that any way it can.
        var xform = Transform(ent);
        drone.Threat = _transform.GetWorldPosition(args.Origin is { } origin && !TerminatingOrDeleted(origin)
            && Transform(origin).MapID == xform.MapID ? Transform(origin) : xform);
    }

    /// <summary>A beam is gone as soon as it is fired, so it is noticed there and then, as far as it went.</summary>
    private void OnBeam(Entity<HitscanAmmoComponent> ent, ref HitscanRaycastFiredEvent args)
    {
        if (_drones.Count == 0)
            return;

        var from = _transform.ToMapCoordinates(args.FromCoordinates);
        var path = args.ShotDirection * args.DistanceTried;
        foreach (var drone in _drones)
        {
            if (TryComp<WGSearchDroneComponent>(drone.Entity, out var comp) && Transform(drone.Entity).MapID == from.MapId
                && Passes(from.Position, path, _transform.GetWorldPosition(drone.Entity), comp.FleeRange) && !Indoors(from, path))
                drone.Threat = from.Position;
        }
    }

    /// <summary>Whether a beam ends aboard the ship it was fired in, as in a gunfight inside.</summary>
    private bool Indoors(MapCoordinates from, Vector2 path)
    {
        return _map.TryFindGridAt(from, out var start, out _) && _map.TryFindGridAt(from.Offset(path), out var end, out _) && start == end;
    }

    /// <summary>
    /// Where a shot comes from that passes a drone before its next step, or null. Only what floats loose near it is looked
    /// at, so neither a battle far away nor a gunfight inside a ship costs or alarms it.
    /// </summary>
    private Vector2? ShotFrom(WGSearchDroneComponent comp, EntityUid map, Vector2 at)
    {
        var step = (float) FlightStep.TotalSeconds;
        var reach = 2f * (comp.FleeRange + _cfg.GetCVar(CVars.MaxLinVelocity) * step);
        _near.Clear();
        _lookup.GetLocalEntitiesIntersecting(map, Box2.CenteredAround(at, new Vector2(reach, reach)), _near,
            LookupFlags.Dynamic | LookupFlags.Sensors | LookupFlags.Approximate); // most rounds are sensors
        foreach (var uid in _near)
        {
            // One that has landed lies still.
            if (!TryComp<ProjectileComponent>(uid, out var shot) || shot.Weapon == null || shot.ProjectileSpent
                || !TryComp<PhysicsComponent>(uid, out var body) || body.LinearVelocity.LengthSquared() < 1f)
                continue;

            var spot = _transform.GetWorldPosition(uid);
            if (Passes(spot, body.LinearVelocity * step, at, comp.FleeRange))
                return spot - Vector2.Normalize(body.LinearVelocity) * SectorRange;
        }

        return null;
    }

    /// <summary>Whether something that moves along a path comes within a range of a spot.</summary>
    private static bool Passes(Vector2 from, Vector2 path, Vector2 spot, float range)
    {
        var length = path.LengthSquared();
        var along = length > 0f ? Math.Clamp(Vector2.Dot(spot - from, path) / length, 0f, 1f) : 0f;
        return (from + path * along - spot).LengthSquared() <= range * range;
    }

    /// <summary>
    /// Sends a drone away from a shot. A ship it hadn't scanned to the end isn't dealt with, so it may come back for it.
    /// </summary>
    private void Flee(Drone drone, WGSearchDroneComponent comp, EntityUid map, Vector2 at, Vector2 from)
    {
        drone.Contact = null;
        drone.Fleeing = true;

        var away = at - from;
        away = away.LengthSquared() < 1f ? _random.NextAngle().ToVec() : Vector2.Normalize(away);
        // One that is outside the middle already isn't kept in it.
        var central = drone.Central && at.Length() <= CentralRange;
        foreach (var turn in FleeTurns)
        {
            var spot = at + turn.RotateVec(away) * comp.FleeDistance;
            if (!Clear(map, spot, central))
                continue;

            Head(drone, at, spot);
            return;
        }

        // Nowhere to go, as when the edge has come in over it: towards the middle.
        Head(drone, at, at * MathF.Max(0f, 1f - comp.FleeDistance / at.Length()));
    }

    // The search.

    /// <inheritdoc/>
    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.CurTime;
        if (now >= _nextTargets)
        {
            _nextTargets = now + TargetStep;
            PushAll(true);
        }

        if (now >= _nextRepair)
        {
            _nextRepair = now + RepairStep;
            DropAbsentWatchers();
            foreach (var drone in _drones)
            {
                Repair(drone.Entity);
                Detach(drone);

                // A ship may have shoved a paused one since.
                if (!drone.Active)
                    Apply(drone);
            }
        }

        foreach (var drone in _drones)
        {
            Ride(drone, frameTime);
        }

        if (now < _nextFlight || !_drones.Exists(d => d.Active))
            return;

        _nextFlight = Next(_nextFlight, FlightStep, now);
        if (now >= _nextChart)
            Chart();

        var sense = now >= _nextSense;
        if (sense)
            _nextSense = Next(_nextSense, SenseStep, now);

        // A drone that retires leaves the list.
        foreach (var drone in _drones.ToArray())
        {
            if (!drone.Active)
                continue;

            Fly(drone, now, sense);
            Apply(drone);
        }
    }

    /// <summary>When a step is due again, counted from when it was due, so steps don't stretch to the server's ticks.</summary>
    private static TimeSpan Next(TimeSpan due, TimeSpan step, TimeSpan now) => due + step > now ? due + step : now + step;

    /// <summary>Mends a second's worth of a drone's damage, each kind in proportion.</summary>
    private void Repair(EntityUid uid)
    {
        if (!TryComp<WGSearchDroneComponent>(uid, out var comp) || !TryComp<DamageableComponent>(uid, out var damage)
            || damage.TotalDamage <= 0)
            return;

        _damageable.SetDamage(uid, damage, damage.Damage * MathF.Max(0f, 1f - comp.Repair / damage.TotalDamage.Float()));
    }

    /// <summary>Notes where every player's ship and every station is.</summary>
    private void Chart()
    {
        _nextChart = _timing.CurTime + ChartStep;
        _shipChart.Clear();
        _stations.Clear();
        _stationChart.Clear();
        foreach (var uid in Hulls())
        {
            if (TerminatingOrDeleted(uid) || !TryComp<MapGridComponent>(uid, out var grid))
                continue;

            if (_ships.IsPort(uid) && Transform(uid).MapUid is { } map)
            {
                _stations.Add((uid, grid));
                Encircle(map, Centre((uid, grid)), grid.LocalAABB.Size.Length() / 2f + StationMargin);
            }
            else if (PlayerShip(uid))
            {
                _shipChart.Add(uid);
            }
        }
    }

    /// <summary>
    /// Adds a circle to keep out of. One that overlaps another grows to take both in, or a drone could be sent back and
    /// forth between the two.
    /// </summary>
    private void Encircle(EntityUid map, Vector2 centre, float radius)
    {
        for (var i = 0; i < _stationChart.Count; i++)
        {
            var (otherMap, other, otherRadius) = _stationChart[i];
            var distance = (other - centre).Length();
            if (otherMap != map || distance >= radius + otherRadius)
                continue;

            _stationChart.RemoveAt(i);
            if (distance + otherRadius > radius)
            {
                var both = MathF.Max(otherRadius, (distance + radius + otherRadius) / 2f);
                centre = both > otherRadius ? centre + (other - centre) * ((both - radius) / distance) : other;
                radius = both;
            }

            // The larger circle may reach one already passed over.
            i = -1;
        }

        _stationChart.Add((map, centre, radius));
    }

    private Vector2 Centre(Entity<MapGridComponent> grid)
    {
        return Vector2.Transform(grid.Comp.LocalAABB.Center, _transform.GetWorldMatrix(grid));
    }

    /// <summary>One step of a flight: out of a hull, away from a shot, after a ship, or on to the next spot.</summary>
    private void Fly(Drone drone, TimeSpan now, bool sense)
    {
        var xform = Transform(drone.Entity);
        if (!TryComp<WGSearchDroneComponent>(drone.Entity, out var comp) || xform.MapUid is not { } map)
            return;

        var at = _transform.GetWorldPosition(xform);
        if (HullAt(xform.MapID, at) is { } hull)
        {
            LeaveHull(drone, hull, at, now);
            return;
        }

        drone.Hull = null;
        var shot = drone.Fleeing ? null : drone.Threat ?? ShotFrom(comp, map, at);
        drone.Threat = null;

        // A shot ends its shadowing as running out of time does, but only breaks off a scan.
        var done = drone.Contact != null && (shot == null ? !Follow(drone, comp, map, at, now) : drone.ShadowUntil != null);
        if (done)
        {
            var found = drone.ShadowUntil != null;
            Leave(drone, comp, now);
            if (found && drone.Has(WGSearchDroneOptions.RetireOnFind))
            {
                Destroy(drone);
                return;
            }
        }

        if (shot is { } from)
            Flee(drone, comp, map, at, from);
        else if (done)
            Wander(drone, map, at);

        if (drone.Contact == null && sense && !drone.Fleeing)
            Sense(drone, comp, map, at, now);

        if (drone.Contact is { } contact && TryComp<MapGridComponent>(contact, out var grid))
        {
            var ship = Centre((contact, grid));
            Steer(drone, map, at, ship, (ship - at).Length() <= comp.ScanRange - ScanSlack);
            return;
        }

        if ((drone.Goal - at).Length() <= Arrived || now >= drone.GiveUp)
            Wander(drone, map, at);

        Steer(drone, map, at, drone.Goal, false);
    }

    // A ship can fly over a drone and leave it inside. It looks for the way out and does nothing else meanwhile.

    /// <summary>The ship, wreck or rock whose deck is under a spot, or else one whose bounds it lies within.</summary>
    private Entity<MapGridComponent>? HullAt(MapId map, Vector2 at)
    {
        if (_map.TryFindGridAt(map, at, out var under, out var deck))
            return (under, deck);

        _around.Clear();
        _map.FindGridsIntersecting(map, Box2.CenteredAround(at, Vector2.One), ref _around, true, false);
        foreach (var grid in _around)
        {
            if (grid.Comp.LocalAABB.Contains(Vector2.Transform(at, _transform.GetInvWorldMatrix(grid))))
                return grid;
        }

        return null;
    }

    /// <summary>
    /// Sets a drone on its way out of a hull, tile by tile through open doors and holes. With every way shut it waits at the
    /// first door on the shortest way out.
    /// </summary>
    private void LeaveHull(Drone drone, Entity<MapGridComponent> hull, Vector2 at, TimeSpan now)
    {
        _around.Clear();
        _map.FindGridsIntersecting(Transform(hull).MapID, _lookup.GetWorldAABB(hull), ref _around, true, false);
        var spot = Vector2.Transform(at, _transform.GetInvWorldMatrix(hull));
        var here = _map.LocalToTile(hull, hull, new EntityCoordinates(hull, spot));

        // Caught in a wall as the hull closed round it, it comes free on the nearest side.
        if (CostOf(hull, here) != OpenTile && _map
                .GetLocalTilesIntersecting(hull, hull, Box2.CenteredAround(spot, new Vector2(WallReach, WallReach)), false)
                .Select(tile => tile.GridIndices)
                .Where(tile => CostOf(hull, tile) == OpenTile)
                .OrderBy(tile => (_map.TileCenterToVector(hull, tile) - spot).LengthSquared())
                .Cast<Vector2i?>()
                .FirstOrDefault() is { } open)
        {
            here = open;
            spot = _map.TileCenterToVector(hull, open);
            _transform.SetWorldPosition(drone.Entity, Vector2.Transform(spot, _transform.GetWorldMatrix(hull)));
        }

        // A tile is passed once the drone is in the middle of it, so it doesn't cut a corner.
        while (drone.WayOut.Count > 0 && (_map.TileCenterToVector(hull, drone.WayOut[0]) - spot).Length() < 0.2f)
        {
            drone.WayOut.RemoveAt(0);
        }

        if (drone.Hull != hull.Owner || now >= drone.NextWayOut && !Open(drone, hull, here))
        {
            drone.WayOut = WayOut(hull, here);
            drone.NextWayOut = now + WayOutStep;
        }

        drone.Hull = hull;
        drone.Aim = Open(drone, hull, here) ? _map.TileCenterToVector(hull, drone.WayOut[0])
            : CostOf(hull, here) == OpenTile ? _map.TileCenterToVector(hull, here)
            : spot;

        // At once, or it would fly on through the ship for another tick.
        Ride(drone, (float) _timing.TickPeriod.TotalSeconds);
    }

    /// <summary>Whether a drone can go on to the next tile of its way out. It can't once a wall has swept it away from there.</summary>
    private bool Open(Drone drone, Entity<MapGridComponent> hull, Vector2i here)
    {
        return drone.WayOut.Count > 0 && (drone.WayOut[0] - here).LengthSquared <= 1f && CostOf(hull, drone.WayOut[0]) == OpenTile;
    }

    /// <summary>
    /// Moves a drone along with the hull it is in and towards its next tile. That takes every tick, or a ship that turns or
    /// brakes would sweep it against a wall.
    /// </summary>
    private void Ride(Drone drone, float frameTime)
    {
        if (drone.Hull is not { } hull || !drone.Active || TerminatingOrDeleted(hull) || !TryComp<WGSearchDroneComponent>(drone.Entity, out var comp))
            return;

        var spot = Vector2.Transform(_transform.GetWorldPosition(drone.Entity), _transform.GetInvWorldMatrix(hull));
        var velocity = _physics.GetLinearVelocity(hull, spot);
        var way = drone.Aim - spot;
        if (way.LengthSquared() > 0.0001f)
        {
            var heading = _transform.GetWorldRotation(hull).RotateVec(Vector2.Normalize(way));
            velocity += heading * MathF.Min(comp.WayOutSpeed, way.Length() / frameTime);
            if (way.LengthSquared() > 0.04f)
                _transform.SetWorldRotation(drone.Entity, heading.ToWorldAngle());
        }

        _physics.SetLinearVelocity(drone.Entity, velocity);
    }

    /// <summary>The tiles from one in a hull to the nearest side of it and of all that is docked to it, or none if there is no way.</summary>
    private List<Vector2i> WayOut(Entity<MapGridComponent> hull, Vector2i from)
    {
        var inverse = _transform.GetInvWorldMatrix(hull);
        var bounds = hull.Comp.LocalAABB;
        foreach (var grid in _around)
        {
            bounds = bounds.Union(inverse.TransformBox(_lookup.GetWorldAABB(grid)));
        }

        var low = bounds.BottomLeft.Floored() - Vector2i.One;
        var high = bounds.TopRight.Ceiled();
        var sides = new Vector2i[] { new(low.X, from.Y), new(high.X, from.Y), new(from.X, low.Y), new(from.X, high.Y) };
        var path = _pathfinding.GetPath(new PathfindingSystem.SimplePathArgs
        {
            Start = from,
            End = sides.MinBy(side => (side - from).LengthSquared),
            TileCost = tile => CostOf(hull, tile),
        });

        return path.Path?.Skip(1).ToList() ?? new List<Vector2i>();
    }

    /// <summary>
    /// What it costs to fly over a tile, or 0 if a wall or window of any hull round it is there. A shut door costs so much that
    /// every open way is taken first.
    /// </summary>
    private float CostOf(Entity<MapGridComponent> hull, Vector2i tile)
    {
        var cost = OpenTile;
        foreach (var grid in _around)
        {
            var there = grid.Owner == hull.Owner ? tile : _map.WorldToTile(grid, grid, _map.GridTileToWorldPos(hull, hull, tile));
            foreach (var uid in _map.GetAnchoredEntities(grid, grid, there))
            {
                if (!TryComp<PhysicsComponent>(uid, out var body) || !body.CanCollide || !body.Hard || (body.CollisionLayer & Walls) == 0)
                    continue;

                if (!HasComp<DoorComponent>(uid))
                    return 0f;

                cost = ShutDoor;
            }
        }

        return cost;
    }

    /// <summary>Scans the ship the drone is after, or shadows it. False once it is done with the ship.</summary>
    private bool Follow(Drone drone, WGSearchDroneComponent comp, EntityUid map, Vector2 at, TimeSpan now)
    {
        var ship = drone.Contact!.Value;
        if (!TryComp<MapGridComponent>(ship, out var grid) || Transform(ship).MapUid != map || !Searchable((ship, grid)))
            return false;

        var spot = Centre((ship, grid));
        var distance = (spot - at).Length();
        if (!InBounds(map, spot, drone.Central))
            return false;

        if (drone.ShadowUntil is { } until)
        {
            // It reports only what it can still see.
            if (!Aboard(drone, ship) || distance > comp.NoticeRange)
                return false;

            if (now >= drone.NextReport)
            {
                drone.NextReport = now + comp.ShadowReport;
                Report(drone, (ship, grid));
            }

            return now < until;
        }

        if (distance > comp.ScanRange)
            return now < drone.GiveUp;

        drone.Scanned += FlightStep;
        if (drone.Scanned < comp.ScanTime)
            return true;

        if (!Aboard(drone, ship))
        {
            drone.Ignored[ship] = WrongShip;
            return false;
        }

        // A find without shadowing is one that is over at once.
        Report(drone, (ship, grid));
        drone.ShadowUntil = drone.Has(WGSearchDroneOptions.Shadow) ? now + comp.ShadowTime : now;
        drone.NextReport = now + comp.ShadowReport;
        return now < drone.ShadowUntil;
    }

    /// <summary>Whether the target is the ship itself, or someone aboard it.</summary>
    private bool Aboard(Drone drone, EntityUid ship)
    {
        return drone.Person
            ? TryComp(drone.Wanted, out TransformComponent? xform) && xform.GridUid == ship
            : drone.Wanted == ship;
    }

    /// <summary>Lets go of the ship a drone is after, and leaves it alone for a while unless it is marked as the wrong one.</summary>
    private void Leave(Drone drone, WGSearchDroneComponent comp, TimeSpan now)
    {
        var ship = drone.Contact!.Value;
        if (drone.Ignored.GetValueOrDefault(ship) <= now)
            drone.Ignored[ship] = now + comp.IgnoreTime;
        drone.Contact = null;
        drone.ShadowUntil = null;
    }

    /// <summary>Goes after the nearest ship the drone can sense and has not dealt with yet.</summary>
    private void Sense(Drone drone, WGSearchDroneComponent comp, EntityUid map, Vector2 at, TimeSpan now)
    {
        var nearest = float.MaxValue;
        EntityUid? found = null;
        foreach (var ship in _shipChart)
        {
            if (!TryComp<MapGridComponent>(ship, out var grid) || Transform(ship).MapUid != map
                // The wrong ship is scanned once, and again only when the person has come aboard since.
                || drone.Ignored.TryGetValue(ship, out var until) && now < until && !(until == WrongShip && Aboard(drone, ship))
                // A ship that shows its IFF is known for what it is, so only a search for a person looks inside it.
                || !drone.Person && ship != drone.Wanted && !Dark(ship))
                continue;

            var spot = Centre((ship, grid));
            var distance = (spot - at).Length();
            if (distance >= nearest
                || distance > comp.NoticeRange && _detection.IsGridDetected((ship, grid), drone.Entity) == DetectionLevel.Undetected
                || !InBounds(map, spot, drone.Central) || !Searchable((ship, grid)))
                continue;

            nearest = distance;
            found = ship;
        }

        if (found == null)
            return;

        drone.Contact = found;
        drone.Ignored.Remove(found.Value);
        drone.Scanned = TimeSpan.Zero;
        drone.GiveUp = now + comp.ChaseTime;
    }

    /// <summary>Whether a drone may look into a ship: not a new player's, not cloaked, and not at a station.</summary>
    private bool Searchable(Entity<MapGridComponent> ship)
    {
        return PlayerShip(ship) && !HasComp<WGNewbieShipComponent>(ship) && !Hides(ship, IFFFlags.Hide | IFFFlags.HideLabelAlways)
            && !DockedAtStation(ship) && !InsideStation(ship);
    }

    /// <summary>Whether a ship lies within a station's own bounds, as one in a drydock's berth does.</summary>
    private bool InsideStation(Entity<MapGridComponent> ship)
    {
        var centre = Centre(ship);
        var map = Transform(ship).MapID;
        foreach (var station in _stations)
        {
            if (!TerminatingOrDeleted(station) && Transform(station).MapID == map
                && station.Comp.LocalAABB.Contains(Vector2.Transform(centre, _transform.GetInvWorldMatrix(station))))
                return true;
        }

        return false;
    }

    /// <summary>Whether a ship is docked at a station, directly or through other ships.</summary>
    private bool DockedAtStation(EntityUid ship)
    {
        var seen = new HashSet<EntityUid> { ship };
        var open = new Queue<EntityUid>(seen);
        while (open.TryDequeue(out var grid))
        {
            if (_ships.IsPort(grid))
                return true;

            foreach (var dock in _docking.GetDocks(grid))
            {
                if (dock.Comp.DockedWith is { } other && Transform(other).GridUid is { } next && seen.Add(next))
                    open.Enqueue(next);
            }
        }

        return false;
    }

    private bool InBounds(EntityUid map, Vector2 spot, bool central)
    {
        return (!central || spot.Length() <= CentralRange) && InDissonance(map, spot);
    }

    /// <summary>Whether a spot is no further out than Dissonance. An anchor far beyond it holds a pocket of its own, which doesn't count.</summary>
    private bool InDissonance(EntityUid map, Vector2 spot)
    {
        return spot.Length() <= OuterLimit && _lattice.BandAt(map, spot) <= LastBand;
    }

    /// <summary>Whether a drone may fly to a spot: in bounds, and clear of the stations.</summary>
    private bool Clear(EntityUid map, Vector2 spot, bool central)
    {
        return InBounds(map, spot, central) && !_stationChart.Any(s => s.Map == map && (s.Centre - spot).Length() <= s.Radius);
    }

    /// <summary>Picks a random spot to fly to, inside Dissonance and clear of the stations.</summary>
    private void Wander(Drone drone, EntityUid map, Vector2 at)
    {
        drone.Fleeing = false;
        var goal = Vector2.Zero;
        var reach = drone.Central ? CentralRange : SectorRange;
        for (var i = 0; i < 20; i++)
        {
            // The root spreads the spots evenly over the disc.
            goal = _random.NextAngle().ToVec() * reach * MathF.Sqrt(_random.NextFloat());
            if (Clear(map, goal, drone.Central))
                break;
        }

        Head(drone, at, goal);
    }

    /// <summary>Sends a drone to a spot, for twice the straight flight at most, so one it can't reach doesn't hold it for long.</summary>
    private void Head(Drone drone, Vector2 at, Vector2 goal)
    {
        var speed = Speed(drone);
        drone.Goal = goal;
        drone.GiveUp = _timing.CurTime + TimeSpan.FromSeconds(speed > 0f ? 60f + 2f * (goal - at).Length() / speed : 60f);
    }

    private float Speed(Drone drone)
    {
        var speed = CompOrNull<WGSearchDroneComponent>(drone.Entity)?.Speed ?? 0f;
        return drone.Quiet ? speed / 2f : speed;
    }

    /// <summary>Flies towards a spot, round whatever is in the way and never out of Dissonance, or holds where it is.</summary>
    private void Steer(Drone drone, EntityUid map, Vector2 at, Vector2 goal, bool hold)
    {
        var offset = goal - at;
        if (offset.LengthSquared() < 0.01f)
            return;

        var speed = Speed(drone);
        var heading = PastHulls(map, at, Detour(map, at, offset), speed);

        // It doesn't hold still for a ship that comes at it.
        hold &= !_around.Exists(hull => RunsInto(hull, at, Vector2.Zero));

        // The edge comes in when an anchor is lost. A drone caught outside it flies for the middle, or waits where it is
        // once the last one is gone and there is no middle left.
        if (!InDissonance(map, at))
        {
            hold = !InDissonance(map, Vector2.Zero);
            if (!hold)
                heading = PastHulls(map, at, Detour(map, at, -at), speed);
        }
        else if (!hold && !InDissonance(map, at + heading * speed * (float) SenseStep.TotalSeconds))
        {
            drone.GiveUp = TimeSpan.Zero;
            hold = true;
        }

        _physics.SetLinearVelocity(drone.Entity, hold ? Vector2.Zero : heading * speed);
        _transform.SetWorldRotation(drone.Entity, (hold ? offset : heading).ToWorldAngle());
    }

    /// <summary>The way to go to get round the nearest station in the path, or straight on.</summary>
    private Vector2 Detour(EntityUid map, Vector2 at, Vector2 offset)
    {
        var length = offset.Length();
        var straight = offset / length;
        var heading = straight;
        var nearest = float.MaxValue;
        foreach (var (stationMap, centre, radius) in _stationChart)
        {
            if (stationMap != map)
                continue;

            var to = centre - at;
            var distance = to.Length();
            if (distance <= radius)
                return distance > 0.01f ? -to / distance : Vector2.UnitX;

            var along = Vector2.Dot(to, straight);
            var side = Vector2Helpers.Cross(straight, to);
            if (along <= 0f || along - radius > length || MathF.Abs(side) >= radius || distance >= nearest)
                continue;

            nearest = distance;

            // Along the edge of the circle, on the side the path already leans to.
            var turn = new Angle(MathF.Asin(MathF.Min(1f, radius / distance)));
            heading = (side > 0f ? -turn : turn).RotateVec(to / distance);
        }

        return heading;
    }

    /// <summary>
    /// Turns a heading as little as it takes to miss the ships, wrecks and rocks ahead, as a ship's autopilot does. With no way
    /// past, the heading stays.
    /// </summary>
    private Vector2 PastHulls(EntityUid map, Vector2 at, Vector2 heading, float speed)
    {
        _around.Clear();
        _map.FindGridsIntersecting(Transform(map).MapID, Box2.CenteredAround(at, new Vector2(HullsNear, HullsNear)), ref _around, true, false);
        foreach (var turn in Turns)
        {
            var way = turn.RotateVec(heading);
            if (!_around.Exists(hull => RunsInto(hull, at, way * speed)))
                return way;
        }

        return heading;
    }

    /// <summary>Whether a drone at this velocity soon runs into a hull. A big one counts from further off, as it takes longer to get round.</summary>
    private bool RunsInto(Entity<MapGridComponent> hull, Vector2 at, Vector2 velocity)
    {
        // As seen from the hull, which may be under way itself.
        velocity -= _physics.GetMapLinearVelocity(hull);
        var speed = velocity.Length();
        if (speed < 1f)
            return false;

        var inverse = _transform.GetInvWorldMatrix(hull);
        var ray = new Ray(Vector2.Transform(at, inverse), Vector2.TransformNormal(velocity / speed, inverse));
        var bounds = hull.Comp.LocalAABB;
        var wide = bounds.Enlarged(HullMargin);
        // One that is nearer than it should be may still fly along the hull or away from it.
        return ray.Intersects(wide.Contains(ray.Position) ? bounds : wide, out var distance, out _)
            && distance < speed * LookAhead + bounds.Size.Length() / 2f;
    }

    /// <summary>
    /// Shows on the consoles where the target is, and calls it out if the drone is set to. A shadowing drone brings its last
    /// sighting up to date instead of adding another.
    /// </summary>
    private void Report(Drone drone, Entity<MapGridComponent> ship)
    {
        var place = Centre(ship).Rounded();
        var sighting = new WGSearchDroneSighting(_ticker.RoundDuration(), drone.Packed, TargetName(drone),
            drone.Person ? Name(ship) : null, place);

        if (drone.ShadowUntil != null && _sightings.FindIndex(s => s.Drone == drone.Id) is >= 0 and var last)
            _sightings.RemoveAt(last);

        Keep(drone, sighting);
        var text = Loc.GetString(sighting.Ship == null ? "wg-search-drone-found-ship" : "wg-search-drone-found-person",
            ("target", sighting.Target), ("ship", sighting.Ship ?? string.Empty), ("x", (int) place.X), ("y", (int) place.Y));
        Call(drone, text);

        _adminLog.Add(LogType.Action, LogImpact.Low, $"{ToPrettyString(drone.Entity)} found {ToPrettyString(drone.Wanted):target} at {place}");
        PushAll();
    }

    /// <summary>Puts a sighting at the top of the consoles' list, which holds only the latest.</summary>
    private void Keep(Drone drone, WGSearchDroneSighting sighting)
    {
        _sightings.Insert(0, (drone.Id, sighting));
        if (_sightings.Count > MaxSightings)
            _sightings.RemoveRange(MaxSightings, _sightings.Count - MaxSightings);
    }

    /// <summary>Says something on the Viper channel, if the drone is set to.</summary>
    private void Call(Drone drone, string text)
    {
        if (drone.Has(WGSearchDroneOptions.RadioCall))
            _radio.SendRadioMessage(drone.Entity, text, WGVgContractSystem.ViperChannel, drone.Entity);
    }
}
