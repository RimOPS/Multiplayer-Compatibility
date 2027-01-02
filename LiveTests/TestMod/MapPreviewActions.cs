using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Map Preview: a player who selects world tiles, the previews their game generates for them on the mod's own thread, and
// the real maps generated meanwhile. Previews are each player's own, so only the real maps are compared.
public static partial class Actions
{
    private const string PreviewGenerator = "MapPreview.MapPreviewGenerator";

    // The longest that a preview is held for a real map to begin, and that a selected tile may go without a preview before
    // the player goes on to the next.
    private const int PreviewWaitSeconds = 30;

    private static readonly Harmony PreviewHarmony = new("rwmt.live-tests.map-preview");

    private static readonly Stopwatch PreviewClock = Stopwatch.StartNew();

    // Written by the mod's thread too, so every use holds the list's lock.
    private static readonly List<PreviewRun> Previews = [];

    private static readonly List<MapRun> GeneratedMaps = [];

    private static readonly HashSet<string> SpeedsSeen = [];

    // Closed while the next preview is to wait for a real map.
    private static readonly ManualResetEventSlim MapBegun = new(true);

    private static bool _watchSpeeds;

    private static List<PlanetTile> _tilesToBrowse;
    private static List<object> _browsed;
    private static PlanetTile _browsedTile;
    private static int _previewsBefore;
    private static long _selectedAt;
    private static int _browseFrom;
    private static string _browseCaravan;

    private static MapRun _mapRun;

    private sealed class PreviewRun
    {
        public int Tile;
        public long From;
        public long? To;
        public string Error;
    }

    private sealed class MapRun
    {
        public int Tile;
        // The tile of the preview that was under way when the game began to generate the map.
        public int? DuringPreviewOf;
        // How long the mod held the game back for that preview, in milliseconds like the times.
        public long Waited;
        public long From;
        public long? To;
        public string Error;
    }

    private static void RegisterMapPreview()
    {
        if (!ModsConfig.IsActive("m00nl1ght.mappreview"))
        {
            return;
        }

        Sync.RegisterSyncMethod(typeof(Actions), nameof(MakePreviewSite));
        StateGroups["map_previews"] = _ => MapPreviewState();
        StateGroups["all_maps"] = _ => AllMapsState();
        ExactConditions["caravan near"] = request =>
        {
            var caravan = NamedWorldObject(Str(request, "caravan")) as Caravan;
            Require(caravan != null, "Say which named caravan with \"caravan\"");
            var ticks = Int(request, "ticks", 0);
            return () => TicksToArrival(caravan) <= ticks;
        };
        // The mod's own loader brings in its code, which may be after the test mod.
        LongEventHandler.ExecuteWhenFinished(PatchMapPreview);
    }

    private static void PatchMapPreview()
    {
        PreviewHarmony.Patch(AccessTools.Method(PreviewGenerator + ":GeneratePreview"),
            prefix: new HarmonyMethod(typeof(Actions), nameof(PreviewStarts)),
            finalizer: new HarmonyMethod(typeof(Actions), nameof(PreviewEnds)));
        PreviewHarmony.Patch(AccessTools.Method(PreviewGenerator + ":GenerateContentsIntoPreview"),
            prefix: new HarmonyMethod(typeof(Actions), nameof(HoldPreview)));
        var generateMap = AccessTools.Method(typeof(MapGenerator), nameof(MapGenerator.GenerateMap));
        // Before the mod's own prefix, which waits for a preview that is under way, and after it.
        PreviewHarmony.Patch(generateMap,
            prefix: new HarmonyMethod(typeof(Actions), nameof(MapStarts)) { priority = Priority.First + 100 },
            finalizer: new HarmonyMethod(typeof(Actions), nameof(MapEnds)));
        PreviewHarmony.Patch(generateMap,
            prefix: new HarmonyMethod(typeof(Actions), nameof(MapWaited)) { priority = Priority.Last });
        PreviewHarmony.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.Update)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(BrowseOn)));
    }

    // On the mod's thread.
    private static void PreviewStarts(object __0, out PreviewRun __state)
    {
        var tile = (PlanetTile)AccessTools.Property(__0.GetType(), "MapTile").GetValue(__0);
        __state = new PreviewRun { Tile = tile.tileId, From = PreviewClock.ElapsedMilliseconds };
        lock (Previews)
        {
            Previews.Add(__state);
        }
    }

    // On the mod's thread.
    private static void PreviewEnds(PreviewRun __state, Exception __exception)
    {
        lock (Previews)
        {
            __state.Error = __exception?.ToString();
            __state.To = PreviewClock.ElapsedMilliseconds;
        }
    }

    // On the mod's thread, which by now has marked itself as generating. A preview usually takes well under a
    // second, so without this it would be chance whether one is under way when the caravan arrives.
    private static void HoldPreview()
    {
        MapBegun.Wait(PreviewWaitSeconds * 1000);
    }

    private static void MapStarts(MapParent parent)
    {
        lock (Previews)
        {
            _mapRun = new MapRun
            {
                Tile = parent?.Tile.tileId ?? -1,
                From = PreviewClock.ElapsedMilliseconds,
                DuringPreviewOf = Previews.LastOrDefault(p => p.To == null)?.Tile,
            };
        }

        GeneratedMaps.Add(_mapRun);
        MapBegun.Set();
    }

    private static void MapWaited()
    {
        _mapRun.Waited = PreviewClock.ElapsedMilliseconds - _mapRun.From;
    }

    private static void MapEnds(Exception __exception)
    {
        _mapRun.Error = __exception?.ToString();
        _mapRun.To = PreviewClock.ElapsedMilliseconds;
    }

    /// <summary>
    /// Selects "count" world tiles around the colony on this peer, one after another, as a player's clicks on the world map
    /// do. The next one is selected once the mod has generated the preview of the last, or after 30 seconds without
    /// one. With "caravan" the first is selected when that named caravan is "ticks" ticks or fewer from its goal, and its
    /// preview is not finished before a real map begins to generate. The player must look at the world. The state
    /// group "map_previews" reports the tiles done. For example
    /// {"count": 10, "caravan": "travellers", "ticks": 60}.
    /// </summary>
    [DebugAction(Category, "Live: browse tiles", allowedGameStates = AllowedGameStates.Playing)]
    public static void BrowseTiles()
    {
        RequireInterface("Select tiles from the interface, like a player");
        Require(WorldRendererUtility.WorldSelected, "The player does not look at the world");
        var request = Request();
        var caravan = Str(request, "caravan");
        Require((caravan == null) || (NamedWorldObject(caravan) is Caravan), $"{caravan} is not a caravan");
        _browseCaravan = caravan;
        _browseFrom = Int(request, "ticks", 0);
        _browsed = [];
        _browsedTile = PlanetTile.Invalid;
        _tilesToBrowse = TilesToPreview(Int(request, "count", 1));
        Emit("browsing", new { tiles = _tilesToBrowse.Select(t => t.tileId).ToArray() });
    }

    // The nearest tiles where a base can stand and nothing does yet.
    private static List<PlanetTile> TilesToPreview(int count)
    {
        var home = Find.Maps.First().Tile;
        var seen = new HashSet<PlanetTile> { home };
        var found = new List<PlanetTile>();
        var edge = new List<PlanetTile> { home };
        while ((found.Count < count) && (edge.Count > 0))
        {
            edge = edge.SelectMany(NeighboursOf).Where(seen.Add).ToList();
            found.AddRange(edge.Where(t => NotFree(t) == null));
        }

        Require(found.Count >= count, $"Only {found.Count} tiles can be previewed");
        return found.Take(count).ToList();
    }

    private static void BrowseOn()
    {
        if (!GameReady)
        {
            return;
        }

        if (_watchSpeeds)
        {
            SpeedsSeen.Add($"map {Find.Maps.First().AsyncTime().DesiredTimeSpeed}, game {Find.TickManager.CurTimeSpeed}");
        }

        if (_tilesToBrowse == null)
        {
            return;
        }

        if (_browseCaravan != null)
        {
            if ((NamedWorldObject(_browseCaravan) is Caravan caravan) && (TicksToArrival(caravan) > _browseFrom))
            {
                return;
            }

            _browseCaravan = null;
            MapBegun.Reset();
        }

        if (_browsedTile.Valid && !TileDone())
        {
            return;
        }

        if (_tilesToBrowse.Count == 0)
        {
            _tilesToBrowse = null;
            return;
        }

        _browsedTile = _tilesToBrowse[0];
        _tilesToBrowse.RemoveAt(0);
        lock (Previews)
        {
            _previewsBefore = Previews.Count;
        }

        _selectedAt = PreviewClock.ElapsedMilliseconds;
        Find.WorldSelector.ClearSelection();
        Find.WorldSelector.SelectedTile = _browsedTile;
    }

    private static bool TileDone()
    {
        PreviewRun preview;
        lock (Previews)
        {
            preview = Previews.Skip(_previewsBefore).FirstOrDefault(p => p.Tile == _browsedTile.tileId);
            if (preview is { To: null })
            {
                return false;
            }
        }

        if ((preview == null) && ((PreviewClock.ElapsedMilliseconds - _selectedAt) < (PreviewWaitSeconds * 1000)))
        {
            return false;
        }

        _browsed.Add(new
        {
            tile = _browsedTile.tileId,
            previewed = preview != null,
            ms = preview?.To - preview?.From,
            error = preview?.Error,
        });
        return true;
    }

    // Until it enters the last tile of its way; int.MaxValue before that.
    private static int TicksToArrival(Caravan caravan)
    {
        var pather = caravan.pather;
        // As the game counts it: a costly tile takes 30000 ticks at most.
        return pather.Moving && (pather.nextTile == pather.Destination)
            ? (int)(pather.nextTileCostLeft / Math.Max(1f, pather.nextTileCostTotal / 30000f))
            : int.MaxValue;
    }

    /// <summary>
    /// Starts to note every speed that this peer's colony, and its game, run at from now on, which the state group
    /// "map_previews" reports.
    /// </summary>
    [DebugAction(Category, "Live: watch speeds", allowedGameStates = AllowedGameStates.Playing)]
    public static void WatchSpeeds()
    {
        SpeedsSeen.Clear();
        _watchSpeeds = true;
        Emit("watching_speeds", new { });
    }

    /// <summary>
    /// Puts a site without enemies, a lump of ore, on a free tile next to the colony, on every peer, and names it "name".
    /// </summary>
    [DebugAction(Category, "Live: preview site", allowedGameStates = AllowedGameStates.Playing)]
    public static void MakePreviewSiteRequest()
    {
        MakePreviewSite(Str(Request(), "name"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MakePreviewSite(string name)
    {
        RequireSynchronized("Making a site must be synchronized");
        var site = SiteMaker.MakeSite(DefDatabase<SitePartDef>.GetNamed("PreciousLump"), FreeTileNextTo(Find.Maps.First().Tile), null);
        Find.WorldObjects.Add(site);
        Named.worldObjects[name] = site.ID;
        Emit("preview_site_made", new { name, tile = site.Tile.tileId });
    }

    // What only this peer did, so the peers need not agree on it.
    private static object MapPreviewState()
    {
        lock (Previews)
        {
            return new
            {
                browsing = _tilesToBrowse != null,
                browsed = _browsed?.ToArray(),
                previews = Previews.Select(p => new { tile = p.Tile, from = p.From, to = p.To, error = p.Error }).ToArray(),
                maps = GeneratedMaps.Select(m => new
                {
                    tile = m.Tile,
                    during_preview_of = m.DuringPreviewOf,
                    waited = m.Waited,
                    from = m.From,
                    to = m.To,
                    error = m.Error,
                }).ToArray(),
                speeds = SpeedsSeen.OrderBy(s => s).ToArray(),
            };
        }
    }

    // Every map by its ID: its tile and size, its terrain and roofs, and how many of each thing it has.
    private static object AllMapsState()
    {
        return Find.Maps.ToDictionary(m => $"map {m.uniqueID}", m => (object)new
        {
            tile = m.Tile.tileId,
            size = new[] { m.Size.x, m.Size.z },
            terrain_hash = StartingGameSetup.TerrainHash(m),
            roof_hash = m.AllCells.Aggregate(0, (hash, c) =>
                Gen.HashCombineInt(hash, GenText.StableStringHash(m.roofGrid.RoofAt(c)?.defName ?? ""))),
            things = m.listerThings.AllThings.GroupBy(t => t.def.defName).OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count()),
        });
    }
}
