namespace POE2Radar.Core.Game;

/// <summary>
/// WorldAreas.dat provides the catalog. Only live Endgame widgets establish node presence,
/// coordinates, and connectivity. Never synthesize a node from a catalog entry.
/// </summary>
public sealed class Poe2Atlas
{
    private readonly MemoryReader _reader;

    public Poe2Atlas(MemoryReader reader) => _reader = reader;

    /// <summary>One map archetype: its internal code ("MapSteppe"), display name ("Steppe"), an id
    /// (the WorldAreas row index), and the address of its parsed runtime object.</summary>
    public readonly record struct MapType(int Id, string Code, string Name, string Kind, long ParsedObj, long IdStr);

    public const string RecruitmentOutpostCode = "Conquerors_Endgame_Recruit";
    public const string UsableOutpostKind = "Usable Outpost";
    public const string PlayerHideoutCode = "PlayerAtlasHideout";
    public const string PlayerHideoutKind = "Player Hideout";

    public static bool IsUsableRecruitmentOutpost(string code, bool accessible, bool completed) =>
        string.Equals(code, RecruitmentOutpostCode, StringComparison.Ordinal) && accessible && !completed;

    /// <summary>Archetype class derived from the code — drives "valuable map" filtering. (Per-node rolled
    /// content like a boss modifier isn't reachable; this is the map TYPE's inherent class.)</summary>
    public static string Classify(string code)
    {
        if (code == PlayerHideoutCode) return PlayerHideoutKind;
        if (code.StartsWith("Conquerors_Castle_", StringComparison.Ordinal)) return "Castle";
        // Jade Isles uses a Citadel-shaped internal ID but is an anomaly boss map (PR #21).
        if (code == "MapUberBoss_JadeCitadel") return "Boss";
        if (code.Contains("Citadel", StringComparison.Ordinal)) return "Citadel";
        if (code.Contains("UberBoss", StringComparison.Ordinal)) return "Boss";
        if (code.Contains("HildaCampsite", StringComparison.Ordinal) || code.Contains("Wildwood", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Merchant", StringComparison.Ordinal)) return "Merchant";
        if (code.Contains("Unique", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Tower", StringComparison.Ordinal)) return "Tower";
        return "Normal";
    }

    /// <summary>One map type present in the current atlas region (resolved to its archetype code/name).</summary>
    public readonly record struct RegionMap(string Code, string Name, string Kind, long Record);

    /// <summary>The full read result. <see cref="Located"/> is false when the catalog can't be found
    /// (not in/near the atlas, or the layout drifted) — the dashboard shows that state rather than guessing.</summary>
    public sealed record AtlasData(
        bool Located, long CatalogAddr, int CatalogCount,
        IReadOnlyList<MapType> Catalog, IReadOnlyList<RegionMap> Region, string Note);

    /// <summary>Read the loaded WorldAreas table through the current AreaInstance. A prefix
    /// scan also finds MapKeyTier item records, so validate the file and the active row instead.</summary>
    public AtlasData Read(nint anchor = 0, IReadOnlyList<AtlasNodeLive>? nodes = null)
    {
        var region = (nodes ?? Array.Empty<AtlasNodeLive>()).Where(n => n.MapCode.Length > 0)
            .DistinctBy(n => n.MapCode).Select(n => new RegionMap(n.MapCode, n.MapName, n.Kind, n.Element)).ToList();
        AtlasData Missing() => new(false, 0, 0, Array.Empty<MapType>(), region, "WorldAreas table unavailable.");
        if (anchor == 0) return Missing();
        var file = Ptr(anchor + Poe2.AreaInstance.WorldAreasFile);
        var current = Ptr(anchor + Poe2.AreaInstance.AreaInfoPtr);
        if (file == 0 || current == 0) return Missing();
        var path = Ptr(file + Poe2.AreaInfo.FileName);
        if (path == 0 || !string.Equals(_reader.ReadStringUtf16(path, 64), "Data/Balance/WorldAreas.dat",
            StringComparison.OrdinalIgnoreCase)) return Missing();
        var table = Ptr(file + Poe2.AreaInfo.Table);
        if (table == 0 || !_reader.TryReadStruct<StdVector>(table, out var rows)) return Missing();
        const int stride = Poe2.AreaInfo.WorldAreaStride;
        var bytes = (long)rows.Last - rows.First;
        if (!IsCanon(rows.First) || !IsCanon(rows.Last) || rows.Last > rows.End || bytes <= 0 ||
            bytes > stride * 8192 || bytes % stride != 0 || current < rows.First || current >= rows.Last ||
            (current - rows.First) % stride != 0) return Missing();

        var catalog = new List<MapType>();
        var liveCodes = region.Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < bytes / stride; i++)
        {
            var row = rows.First + i * stride;
            var id = Ptr(row + Poe2.AreaInfo.Code);
            if (id == 0) continue;
            var code = _reader.ReadStringUtf16(id, 96);
            if (!code.StartsWith("Map", StringComparison.Ordinal) &&
                !code.StartsWith("Conquerors_", StringComparison.Ordinal) && code != PlayerHideoutCode && !liveCodes.Contains(code)) continue;
            var label = Ptr(row + Poe2.AreaInfo.Name);
            var name = label == 0 ? "" : _reader.ReadStringUtf16(label, 96).Trim();
            if (name.Length == 0) continue;
            catalog.Add(new MapType(i, code, name, Classify(code), row, id));
        }
        if (catalog.Count == 0 || Ptr(anchor + Poe2.AreaInstance.AreaInfoPtr) != current) return Missing();
        return new AtlasData(true, rows.First, catalog.Count, catalog, region, "");
    }

    /// <summary>Derive a readable display name from the internal code: strip the "Map" prefix and common
    /// qualifiers, then space out CamelCase / underscores. "MapRustbowl"→"Rustbowl";
    /// "MapUberBoss_StoneCitadel"→"Stone Citadel"; "MapUniqueMerchant01_Oasis"→"Merchant Oasis". This is
    /// clearly DERIVED (the real localized display name isn't reliably adjacent in memory across builds).</summary>
    public static string Prettify(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var s = code;
        if (s.StartsWith("Map", StringComparison.Ordinal)) s = s[3..];
        s = s.Replace("UberBoss_", "").Replace("PrecursorTower", "Tower ").Replace("Unique", "");
        // Drop a leading "MerchantNN_" style numeric qualifier inside merchant codes.
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=\D)\d{1,2}(?=_|$)", "");
        s = s.Replace("_", " ");
        // Space out CamelCase boundaries.
        var sb = new System.Text.StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(s[i - 1]) || (i + 1 < s.Length && char.IsLower(s[i + 1]))) && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
            sb.Append(c);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static bool IsCanon(nint p) => (ulong)p >= 0x10000 && (ulong)p <= 0x7FFFFFFFFFFF;

    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        return IsCanon(p) ? p : 0;
    }

    // ── Live node graph (atlas nodes are UiElements) ─────────────────────────────────────────────

    /// <summary>One live atlas node. <see cref="X"/>/<see cref="Y"/> are the element's RelativePos
    /// (canvas/screen-space units that the game updates live as you pan; project ×scale + origin to draw).</summary>
    public readonly record struct AtlasNodeLive(
        nint Element, uint Id, uint Content, byte State, byte Biome, byte Flags, byte Completion,
        float X, float Y, float W, float H, float Scale, bool Visible, int IconType,
        int GridX, int GridY, string MapName, string MapCode, IReadOnlyList<string> Tags,
        bool Accessible, bool Completed, string Kind,
        string MapType, string MapGroup, IReadOnlyList<string> MapDataTags)
    {
        /// <summary>The node's atlas grid coordinate (<see cref="Poe2Offsets.AtlasNode.GridPos"/>) — the
        /// key into the connection graph for routing (unique per node; stable while the atlas is open).</summary>
        public (int X, int Y) Grid => (GridX, GridY);
        public bool Unlocked => Accessible || Completed;
        public bool Visited => Completed;
        public bool HasContent => Content != 0 || Tags.Count > 0;
    }

    private readonly object _nodeLock = new(); // ReadNodes is called from both the tick + API threads
    private readonly byte[] _nodeBuf = new byte[0x360]; // single-read scratch covering UiElement + AtlasNode fields (0x000..0x35F)
    private byte[] _childPtrBuf = Array.Empty<byte>();  // reusable bulk-read buffer for canvas children vector
    private nint _nodeVtable;    // cached atlas-node element class vtable
    private nint _nodeCanvas;    // cached parent container holding the node elements
    private int _nodeRetry;      // throttle re-detection when not located
    private int _hiddenTicks;    // counts ticks the cached canvas read as hidden (self-heal a stale cache)
    // Map names and content tags are cached per element and resolved in batches.
    private readonly Dictionary<nint, (string code, string map, string[] content, AtlasMapData.MapMeta meta)> _tagCache = new();
    private static readonly string[] NoTags = Array.Empty<string>();

    // Atlas adjacency is cached until the canvas's edge vector changes bounds.
    private readonly Dictionary<(int, int), List<(int, int)>> _graph = new();
    private nint _graphBegin;
    private nint _graphEnd;
    private int _graphOffset;
    private (int X, int Y)? _currentNodeGrid;

    /// <summary>Whether the Endgame canvas is visible, as opposed to another World tab.</summary>
    public bool IsAtlasOpen(nint inGameState)
    {
        lock (_nodeLock)
        {
            var canvas = EndgameCanvas(Ptr(inGameState + Poe2.InGameState.UiRoot));
            return canvas != 0 && HierarchicallyVisible(canvas);
        }
    }

    public bool IsWorldOpen(nint inGameState)
    {
        lock (_nodeLock)
        {
            var panel = WorldPanel(Ptr(inGameState + Poe2.InGameState.UiRoot));
            return panel != 0 && HierarchicallyVisible(panel);
        }
    }

    /// <summary>Read the live atlas node list. Atlas nodes are all children of one canvas container; we
    /// detect the node element-class + canvas once (BFS, vtable-grouped) and cache them, then each call
    /// just reads the canvas's children (cheap). Re-detects (throttled) if the cache goes stale or the
    /// atlas hasn't been opened yet. Returns empty when not in/near the Atlas.</summary>
    public List<AtlasNodeLive> ReadNodes(nint inGameState)
    {
        var nodes = new List<AtlasNodeLive>();
        var uiRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (uiRoot == 0) return nodes;

        lock (_nodeLock) // called from both the tick thread (BuildAtlasMarks) and the API thread (AtlasJson)
        {
            // Fast path: cached canvas. Cheap gate first — when the Atlas is CLOSED the canvas isn't
            // hierarchically visible, so we skip reading ~1100 nodes (this runs on the tick loop).
            if (_nodeCanvas != 0 && _nodeVtable != 0)
            {
                if (HierarchicallyVisible(_nodeCanvas))
                {
                    _hiddenTicks = 0;
                    if (ReadCanvasNodes(_nodeCanvas, nodes)) return nodes;
                    // read failed → ReadCanvasNodes already Invalidated; fall through to re-detect.
                }
                else
                {
                    _currentNodeGrid = null;
                    // Canvas hidden = atlas closed → normally a cheap return (no node read). BUT the game
                    // RECREATES the atlas panel on close/reopen, so the cached pointer can go stale and
                    // never recover (the old "restart the overlay to fix detection" bug). Guard against
                    // that: drop a cache that's no longer a live element immediately, and force a periodic
                    // re-detect as a self-heal. Otherwise cheap-return.
                    var liveSelf = Ptr(_nodeCanvas + Poe2.UiElement.Self) == _nodeCanvas;
                    if (liveSelf && ++_hiddenTicks % 150 != 0) return nodes;
                    Invalidate();
                }
            }

            var canvas = EndgameCanvas(uiRoot);
            if (canvas == 0 || !HierarchicallyVisible(canvas)) return nodes;

            // Limit discovery retries while the panel is loading.
            if (_nodeRetry++ % 30 != 0) return nodes;
            if (!DetectNodeClass(canvas)) return nodes;
            if (HierarchicallyVisible(_nodeCanvas)) ReadCanvasNodes(_nodeCanvas, nodes);
            return nodes;
        }
    }

    /// <summary>Read the cached canvas's children, keeping those of the node class. Returns false (and
    /// invalidates the cache) if the canvas no longer looks right, forcing a re-detect.</summary>
    private bool ReadCanvasNodes(nint canvas, List<AtlasNodeLive> outNodes)
    {
        var first = Ptr(canvas + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(canvas + Poe2.UiElement.ChildrenEnd, out var last)) { Invalidate(); return false; }
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 20000 || ((long)last - (long)first) % 8 != 0) { Invalidate(); return false; }

        // Bulk-read the child pointer vector in 1 ReadProcessMemory call (instead of `count` syscalls).
        var ptrBytes = (int)(count * 8);
        if (_childPtrBuf.Length < ptrBytes) _childPtrBuf = new byte[ptrBytes];
        if (_reader.TryReadBytes(first, _childPtrBuf.AsSpan(0, ptrBytes)) < ptrBytes) { Invalidate(); return false; }

        var matched = 0;
        _currentNodeGrid = null;
        var resolveBudget = 80;  // cap new content resolves per call → spread the first-read cost
        var allCached = true;    // false if any node was left unresolved this pass (budget spent)
        var buf = _nodeBuf;
        for (int i = 0; i < (int)count; i++)
        {
            var el = (nint)BitConverter.ToInt64(_childPtrBuf, i * 8);
            if (!IsCanon(el)) continue;
            // Single ReadProcessMemory call per node (0x360 bytes) instead of 14 separate syscalls.
            if (_reader.TryReadBytes(el, buf) < buf.Length) continue;
            var vtable = (nint)BitConverter.ToInt64(buf, 0);
            if (vtable != _nodeVtable || (nint)BitConverter.ToInt64(buf, Poe2.UiElement.Self) != el) continue;
            matched++;
            var id = BitConverter.ToUInt32(buf, Poe2.AtlasNode.MapNodeId);
            var contentPtr = (nint)BitConverter.ToInt64(buf, Poe2.AtlasNode.Content);
            var content = IsCanon(contentPtr) ? 1u : 0u;
            var flags = buf[Poe2.AtlasNode.State];
            var state = (byte)(flags & 0x0F);
            var biome = buf[Poe2.AtlasNode.Biome];
            var x = BitConverter.ToSingle(buf, Poe2.UiElement.RelativePos);
            var y = BitConverter.ToSingle(buf, Poe2.UiElement.RelativePos + 4);
            var w = BitConverter.ToSingle(buf, Poe2.UiElement.SizeW);
            var h = BitConverter.ToSingle(buf, Poe2.UiElement.SizeH);
            var scale = BitConverter.ToSingle(buf, Poe2.UiElement.LocalScaleMul);
            var gridX = BitConverter.ToInt32(buf, Poe2.AtlasNode.GridPos);
            var gridY = BitConverter.ToInt32(buf, Poe2.AtlasNode.GridPos + 4);
            if (buf[Poe2.AtlasNode.Current] == 1)
                _currentNodeGrid = (gridX, gridY);
            var uiFlags = BitConverter.ToUInt32(buf, Poe2.UiElement.Flags);
            var visible = ((uiFlags >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
            var accessible = state is 1 or 2;
            var completed = state == 3;
            // Resolved (cached): map names and rolled content tags.
            // Budget-limited per call so the first read doesn't hitch the tick; fills in over a few calls.
            if (!_tagCache.TryGetValue(el, out var resolved))
            {
                if (resolveBudget > 0) { resolved = ResolveTags(el); _tagCache[el] = resolved; resolveBudget--; }
                else { resolved = ("", "", NoTags, default); allCached = false; } // budget spent — retried next call (not cached)
            }
            var kind = IsUsableRecruitmentOutpost(resolved.code, accessible, completed)
                ? UsableOutpostKind : Classify(resolved.code);
            var meta = resolved.meta;             // offline maps.json classification (type/group/tags); default when unmapped
            outNodes.Add(new AtlasNodeLive(el, id, content, state, biome, flags, 0, x, y, w, h, scale, visible, 0, gridX, gridY, resolved.map, resolved.code, resolved.content, accessible, completed, kind,
                meta.Type ?? "", meta.Group ?? "", meta.Tags ?? NoTags));
        }
        if (matched < 8) { outNodes.Clear(); Invalidate(); return false; } // canvas no longer the node container
        AllTagsResolved = allCached;   // true once every node's tags are cached (seed defaults only then)
        EnsureGraph(outNodes);                 // (re)read the connection-edge vector once per canvas (cached)
        return true;
    }

    /// <summary>True once every visible node's tags have been resolved + cached (tag resolution is
    /// budget-limited per read, so it takes a few reads after opening the atlas). Lets callers seed
    /// defaults only when the full map/content set is available.</summary>
    public bool AllTagsResolved { get; private set; }

    private void Invalidate()
    {
        _nodeCanvas = 0;
        _nodeVtable = 0;
        _hiddenTicks = 0;
        AllTagsResolved = false;
        _tagCache.Clear();
        ClearGraph();
        _currentNodeGrid = null;
    }

    private int _graphGridCount;

    private void ClearGraph()
    {
        _graph.Clear();
        _graphGridCount = 0;
        _graphBegin = 0;
        _graphEnd = 0;
        _graphOffset = 0;
    }

    /// <summary>Grid coordinate of the Atlas node with the player marker on the last read.</summary>
    public (int X, int Y)? CurrentNodeGrid()
    {
        lock (_nodeLock) return _currentNodeGrid;
    }

    /// <summary>Read the canvas's connection-edge <see cref="StdVector"/> (<see cref="Poe2Offsets.AtlasGraph"/>)
    /// when its bounds change and build the bidirectional adjacency by grid coord. Each 20-byte edge is
    /// <c>{ int unknown; StdTuple2D&lt;int&gt; source@+0x04; StdTuple2D&lt;int&gt; target@+0x0C }</c>. Bulk-reads
    /// the whole vector in one pass (cheap, ~300 edges). No-op when already built for this canvas. Caller
    /// holds <see cref="_nodeLock"/>.</summary>
    private void EnsureGraph(List<AtlasNodeLive> nodes)
    {
        if (_graphOffset != 0 && TryReadGraph(_graphOffset, nodes)) return;
        if (TryReadGraph(Poe2.AtlasGraph.ConnectionsVec, nodes) ||
            TryReadGraph(Poe2.AtlasGraph.StandaloneConnectionsVec, nodes) ||
            TryReadGraph(Poe2.AtlasGraph.EarlierConnectionsVec, nodes) ||
            TryReadGraph(Poe2.AtlasGraph.ConnectionsVec, nodes, requireStrongMatch: false)) return;
        ClearGraph();
    }

    private bool TryReadGraph(int offset, List<AtlasNodeLive> nodes, bool requireStrongMatch = true)
    {
        var begin = Ptr(_nodeCanvas + offset);
        if (begin == 0 || !_reader.TryReadStruct<nint>(_nodeCanvas + offset + 8, out var end)) return false;
        if (offset == _graphOffset && begin == _graphBegin && end == _graphEnd && nodes.Count == _graphGridCount) return true;
        var bytes = (long)end - (long)begin;
        if (bytes <= 0 || bytes % Poe2.AtlasGraph.EdgeStride != 0 || bytes / Poe2.AtlasGraph.EdgeStride > 200000) return false;
        var count = (int)(bytes / Poe2.AtlasGraph.EdgeStride);
        var buf = new byte[count * Poe2.AtlasGraph.EdgeStride];
        if (_reader.TryReadBytes(begin, buf) < buf.Length) return false;
        var grids = nodes.Select(n => n.Grid).ToHashSet();
        var edges = new List<((int, int) Source, (int, int) Target)>(count);
        for (var i = 0; i < count; i++)
        {
            var o = i * Poe2.AtlasGraph.EdgeStride;
            var sx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff);
            var sy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff + 4);
            var dx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff);
            var dy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff + 4);
            if (!grids.Contains((sx, sy)) || !grids.Contains((dx, dy))) continue;
            if (sx == dx && sy == dy) continue;
            edges.Add(((sx, sy), (dx, dy)));
        }
        // The headers overlap, so prefer a layout with strong endpoint agreement. A sparse
        // primary-layout graph is still usable when the canvas is only partially populated.
        if (edges.Count == 0 || (requireStrongMatch &&
            (edges.Count < Math.Min(3, count) || edges.Count * 4L < count * 3L))) return false;
        ClearGraph();
        foreach (var (source, target) in edges)
        {
            AddEdge(source, target);
            AddEdge(target, source);
        }
        _graphOffset = offset;
        _graphBegin = begin;
        _graphEnd = end;
        _graphGridCount = nodes.Count;
        return true;
    }

    private void AddEdge((int, int) a, (int, int) b)
    {
        if (!_graph.TryGetValue(a, out var list)) { list = new List<(int, int)>(4); _graph[a] = list; }
        if (!list.Contains(b)) list.Add(b);
    }

    /// <summary>A* over the atlas connection graph from <paramref name="start"/> to <paramref name="goal"/>
    /// (both grid coords). Returns the ordered grid-coord path (start … goal inclusive), or null when either
    /// endpoint is absent or the two aren't connected. Cost + heuristic are Euclidean grid distance, so the
    /// result is the fewest-hops / shortest route through the unlocked node mesh. Thread-safe (snapshots the
    /// graph under <see cref="_nodeLock"/>); safe to call from the tick thread alongside ReadNodes.</summary>
    /// <summary>Number of nodes in the cached connection graph (0 ⇒ not built / atlas closed). Diagnostic.</summary>
    public int GraphNodeCount { get { lock (_nodeLock) return _graph.Count; } }

    /// <summary>True if the given grid coord is a vertex in the connection graph (has ≥1 edge). Diagnostic —
    /// a node with no edges can't be a route endpoint.</summary>
    public bool GraphHas((int, int) grid) { lock (_nodeLock) return _graph.ContainsKey(grid); }

    public List<(int X, int Y)>? FindPath((int X, int Y) start, (int X, int Y) goal)
    {
        Dictionary<(int, int), List<(int, int)>> g;
        lock (_nodeLock)
        {
            if (!_graph.ContainsKey(start) || !_graph.ContainsKey(goal)) return null;
            // Snapshot so the search doesn't race a concurrent EnsureGraph rebuild.
            g = new Dictionary<(int, int), List<(int, int)>>(_graph);
        }
        if (start == goal) return new List<(int X, int Y)> { start };

        static float Dist((int X, int Y) a, (int X, int Y) b)
        { float dx = a.X - b.X, dy = a.Y - b.Y; return MathF.Sqrt(dx * dx + dy * dy); }

        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var gScore = new Dictionary<(int, int), float> { [start] = 0f };
        var open = new PriorityQueue<(int, int), float>();   // lazy PQ: stale entries are filtered via gScore
        open.Enqueue(start, Dist(start, goal));

        while (open.Count > 0)
        {
            var cur = open.Dequeue();
            if (cur == goal)
            {
                var path = new List<(int X, int Y)> { cur };
                while (cameFrom.TryGetValue(cur, out var prev)) { cur = prev; path.Add(cur); }
                path.Reverse();
                return path;
            }
            if (!g.TryGetValue(cur, out var neighbours)) continue;
            var baseG = gScore[cur];
            foreach (var nb in neighbours)
            {
                var tentative = baseG + Dist(cur, nb);
                if (gScore.TryGetValue(nb, out var old) && tentative >= old) continue;
                cameFrom[nb] = cur;
                gScore[nb] = tentative;
                open.Enqueue(nb, tentative + Dist(nb, goal));
            }
        }
        return null;
    }

    // Steam 27464856: the badge carries the specific tier (e.g. Deadly Map Boss)
    // even when the headline just says Powerful Map Boss.
    private const int BadgeContentStr = 0x2C8;

    /// <summary>Read + parse a node's content-badge display names (no lock — caller holds <see cref="_nodeLock"/>,
    /// e.g. ResolveTags via ReadCanvasNodes). Returns the display portion of each "[Code|Display]" badge.</summary>
    private List<string> BadgeContentsNoLock(nint el)
    {
        var result = new List<string>();
        var n00 = BadgeContainer(el);
        if (n00 == 0) return result;
        var begin = Ptr(n00 + Poe2.UiElement.Children);
        if (begin == 0 || !_reader.TryReadStruct<nint>(n00 + Poe2.UiElement.ChildrenEnd, out var end)) return result;
        var count = ((long)end - (long)begin) / 8;
        if (count is <= 0 or > 64) return result;
        for (long i = 0; i < count; i++)
        {
            var child = Ptr(begin + (nint)(i * 8));
            if (child == 0) continue;
            var sp = Ptr(child + BadgeContentStr);                  // badge child → content-name ptr
            if (sp == 0) continue;
            var name = ParseBadgeName(_reader.ReadStringUtf16(sp, 96));
            if (name.Length > 0 && !result.Contains(name)) result.Add(name);
        }
        return result;
    }

    /// <summary>The element whose children are the content badges: <c>content_stack_layout[0]</c>. Found by
    /// element id (+0x98) because its position among the node's children moves between patches (it was
    /// node[0], a live dump shows node[1]). Falls back to the old node[0][0] path.</summary>
    private nint BadgeContainer(nint el)
    {
        var first = Ptr(el + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return 0;
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 64) return 0;
        for (long i = 0; i < count; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child == 0) continue;
            var id = Ptr(child + 0x98);
            if (id != 0 && _reader.ReadStringUtf16(id, 32) == "content_stack_layout")
                return Ptr(Ptr(child + Poe2.UiElement.Children));
        }
        var n0 = Ptr(first);
        return n0 == 0 ? 0 : Ptr(Ptr(n0 + Poe2.UiElement.Children));
    }

    /// <summary>Public, lock-guarded variant of <see cref="BadgeContentsNoLock"/> for external callers (F10).</summary>
    public List<string> ReadContentBadges(nint el)
    {
        if (el == 0) return new List<string>();
        lock (_nodeLock) return BadgeContentsNoLock(el);
    }

    /// <summary>"[DeadlyMapBoss|Deadly Map Boss]" → "Deadly Map Boss" (display part after '|'); a bare
    /// "[Code]" → "Code". Returns "" for anything that doesn't look like a real name.</summary>
    private static string ParseBadgeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        int lb = s.IndexOf('['), rb = s.LastIndexOf(']');
        if (lb >= 0 && rb > lb) s = s.Substring(lb + 1, rb - lb - 1);
        int pipe = s.IndexOf('|');
        if (pipe >= 0) s = s[(pipe + 1)..];
        s = s.Trim();
        return LooksLikeName(s) ? s : "";
    }

    /// <summary>DIAGNOSTIC: describe a node's child-tree + scan each content-badge child's offset window
    /// (0x280..0x300) for UTF-16 strings, so we can LOCATE where per-node content (incl. the boss-tier
    /// "Deadly Map Boss" badge) lives on our build — the GameHelper Atlas-main path (node[0][0] children,
    /// +0x290) returned nothing here, so this finds the real layout instead of guessing. Printed by F10.</summary>
    /// <summary>Expedition explosive bonuses rolled on a node, or null. Stat ids matched a live tooltip
    /// (13234 = 50 radius, 13236 = 28 count, 13448 = 47 placement range); they may move with a patch.
    /// Read on every call: element addresses are reused, and there are at most a few pairs per node.</summary>
    public string? ExpeditionBonus(nint el)
    {
        lock (_nodeLock)
        {
            var begin = Ptr(el + Poe2.AtlasNode.ContentVec);
            if (begin == 0 || !_reader.TryReadStruct<nint>(el + Poe2.AtlasNode.ContentVec + 8, out var end)) return null;
            var bytes = (long)end - (long)begin;
            if (bytes is <= 0 or > 512 || bytes % 8 != 0) return null;
            List<string>? parts = null;
            for (var i = 0; i < bytes; i += 8)
            {
                if (!_reader.TryReadStruct<uint>(begin + i, out var id) ||
                    !_reader.TryReadStruct<int>(begin + i + 4, out var value)) return null;
                var name = id switch { 13234 => "Radius", 13236 => "Explosives", 13448 => "Range", _ => null };
                if (name != null) (parts ??= new()).Add($"{name} {value:+0;-0}%");
                // Inferred from one Grand Expedition node (value 7), not yet matched to its tooltip.
                if (id == 26266 && value >= 7) (parts ??= new()).Insert(0, $"★ {value}+ RUNE SLOTS");
            }
            return parts == null ? null : string.Join(" · ", parts);
        }
    }

    public string DumpNode(nint el)
    {
        var sb = new System.Text.StringBuilder();
        lock (_nodeLock)
        {
            void Strings(nint obj, int size, string label)
            {
                for (var off = 0; off < size; off += 8)
                {
                    var p = Ptr(obj + off);
                    if (p == 0) continue;
                    var s = Text(p);
                    var via = "";
                    if (s.Length == 0 && Ptr(p) is var pp && pp != 0) { s = Text(pp); via = "*"; }
                    if (s.Length > 0) sb.AppendLine($"{label}+0x{off:X}{via} = {s}");
                }
            }
            string Text(nint p)
            {
                var wide = _reader.ReadStringUtf16(p, 96);
                if (LooksLikeName(wide)) return wide;
                var narrow = ReadAscii(p, 96);
                return narrow.Length >= 4 ? narrow : "";
            }

            // Content stat pairs (id, value).
            var begin = Ptr(el + Poe2.AtlasNode.ContentVec);
            _reader.TryReadStruct<nint>(el + Poe2.AtlasNode.ContentVec + 8, out var end);
            var bytes = (long)end - (long)begin;
            sb.AppendLine($"ContentVec: {bytes} bytes");
            if (begin != 0 && bytes is > 0 and <= 512)
                for (var i = 0; i + 8 <= bytes; i += 8)
                {
                    _reader.TryReadStruct<uint>(begin + i, out var id);
                    _reader.TryReadStruct<int>(begin + i + 4, out var value);
                    sb.AppendLine($"  stat {id} = {value}");
                }

            var row = Ptr(el + Poe2.AtlasNode.Content);
            sb.AppendLine($"content row: {(row == 0 ? "null" : "present")}");
            if (row != 0)
            {
                Strings(row, 0x100, "row");
                for (var off = 0; off < 0x80; off += 8)
                    if (Ptr(row + off) is var sub && sub != 0) Strings(sub, 0x80, $"row>0x{off:X}>");
            }

            // The node's UI subtree: icons and tooltips hang off child elements.
            var queue = new Queue<(nint el, string path, int depth)>();
            queue.Enqueue((el, "node", 0));
            for (var visited = 0; queue.Count > 0 && visited < 80; visited++)
            {
                var (e, path, depth) = queue.Dequeue();
                Strings(e, 0x500, path);
                var first = Ptr(e + Poe2.UiElement.Children);
                if (depth >= 4 || first == 0 || !_reader.TryReadStruct<nint>(e + Poe2.UiElement.ChildrenEnd, out var last)) continue;
                var count = ((long)last - (long)first) / 8;
                if (count is <= 0 or > 64) continue;
                sb.AppendLine($"{path}: {count} children");
                for (var i = 0; i < count; i++)
                    if (Ptr(first + i * 8) is var child && child != 0) queue.Enqueue((child, $"{path}.{i}", depth + 1));
            }
        }
        return sb.ToString();
    }

    public string DescribeNodeContent(nint el)
    {
        if (el == 0) return "(null element)";
        var sb = new System.Text.StringBuilder();
        lock (_nodeLock)
        {
            int Count(nint e)
            {
                var b = Ptr(e + Poe2.UiElement.Children);
                if (b == 0 || !_reader.TryReadStruct<nint>(e + Poe2.UiElement.ChildrenEnd, out var en)) return -1;
                var c = ((long)en - (long)b) / 8;
                return c is >= 0 and <= 100000 ? (int)c : -1;
            }
            nint Child(nint e, int i)
            {
                var b = Ptr(e + Poe2.UiElement.Children);
                return b == 0 ? 0 : Ptr(b + (nint)(i * 8));
            }
            void ScanStrings(nint e, string lbl)
            {
                for (var off = 0x280; off <= 0x310; off += 8)
                {
                    var p = Ptr(e + off);
                    if (p == 0) continue;
                    var s = _reader.ReadStringUtf16(p, 48);
                    if (LooksLikeName(s)) sb.Append($" {lbl}+0x{off:X}='{s}'");
                }
            }

            var n0 = Child(el, 0);
            var n00 = n0 != 0 ? Child(n0, 0) : 0;
            sb.Append($"tree: node.ch={Count(el)} n0.ch={(n0 != 0 ? Count(n0) : -1)} n00.ch={(n00 != 0 ? Count(n00) : -1)}");
            // Scan the node itself + the two child levels we navigate.
            ScanStrings(el, "node");
            if (n0 != 0) ScanStrings(n0, "n0");
            if (n00 != 0)
            {
                var cnt = Count(n00);
                for (var i = 0; i < cnt && i < 8; i++)
                {
                    var ch = Child(n00, i);
                    if (ch == 0) continue;
                    sb.Append($"\n   n00[{i}]:");
                    ScanStrings(ch, "");
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Multi-source shortest-hop routing over the connection graph: one BFS seeded from every
    /// <paramref name="sources"/> node, then the fewest-hops path from the nearest source reconstructed for
    /// each goal. Returns goal→path (source…goal inclusive) for the REACHABLE goals only. This is the
    /// "route from where I am (or the accessible frontier) to each tracked tile" primitive — far cheaper
    /// than one A* per goal, and it naturally picks the closest entry point. Thread-safe (snapshots the
    /// graph under <see cref="_nodeLock"/>); safe to call from the world thread alongside ReadNodes.</summary>
    public Dictionary<(int X, int Y), List<(int X, int Y)>> RoutesFromSources(
        IReadOnlyCollection<(int, int)> sources, IReadOnlyCollection<(int, int)> goals)
    {
        var result = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
        if (sources.Count == 0 || goals.Count == 0) return result;

        Dictionary<(int, int), List<(int, int)>> g;
        lock (_nodeLock)
        {
            if (_graph.Count == 0) return result;
            g = new Dictionary<(int, int), List<(int, int)>>(_graph);   // snapshot — don't race EnsureGraph
        }

        var srcSet = new HashSet<(int, int)>();
        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var visited = new HashSet<(int, int)>();
        var queue = new Queue<(int, int)>();
        foreach (var s in sources)
            if (g.ContainsKey(s) && srcSet.Add(s) && visited.Add(s)) queue.Enqueue(s);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!g.TryGetValue(cur, out var nbrs)) continue;
            foreach (var nb in nbrs)
            {
                if (!visited.Add(nb)) continue;
                cameFrom[nb] = cur;
                queue.Enqueue(nb);
            }
        }

        foreach (var goal in goals)
        {
            if (!g.ContainsKey(goal)) continue;
            if (srcSet.Contains(goal)) { result[goal] = new List<(int X, int Y)> { goal }; continue; }
            if (!cameFrom.ContainsKey(goal)) continue;
            var path = new List<(int X, int Y)> { goal };
            var cur = goal;
            while (cameFrom.TryGetValue(cur, out var prev)) { cur = prev; path.Add(cur); }
            path.Reverse();
            result[goal] = path;
        }
        return result;
    }

    /// <summary>Resolve a node's content TAGS (display names) via its EndgameMapAtlas row (+0x310):
    /// the headline content (row+0x38 → content row +0x30 name, e.g. "Powerful Map Boss") plus the league
    /// mechanics harvested from the stats sub-struct (row+0x50): stat ids "map_atlas_node_has_&lt;x&gt;"
    /// → "X" (Breach, Delirium, …). Validated live 2026-06-07; re-confirm offsets via Research --atlas-resolve.</summary>
    private (string code, string map, string[] content, AtlasMapData.MapMeta meta) ResolveTags(nint el)
    {
        string code = "", name = "";
        var worldArea = Ptr(el + Poe2.AtlasNode.WorldArea);
        if (worldArea != 0)
        {
            var id = Ptr(worldArea + Poe2.AtlasMapRow.WorldAreaId);
            var label = Ptr(worldArea + Poe2.AtlasMapRow.WorldAreaName);
            if (id != 0) code = _reader.ReadStringUtf16(id, 64);
            if (label != 0) name = _reader.ReadStringUtf16(label, 64);
        }
        // Offline classification layer (atlas_maps.json): type/group/tags keyed by the internal MapId. Adds
        // unique/lineage/arbiter signal Classify() can't derive, and a curated display name as a fallback.
        var meta = AtlasMapData.Shared.Get(code) ?? default;

        var map = (LooksLikeName(name) && name.Length <= 48) ? name.Trim()
                : (!string.IsNullOrEmpty(meta.Name) ? meta.Name
                : (code.StartsWith("Map", StringComparison.Ordinal) ? Prettify(code) : ""));

        var tags = new List<string>(4);

        // A null EndgameMapAtlas row means no headline/mechanic content,
        // but the node may still carry CONTENT BADGES — read below regardless).
        var row = Ptr(el + Poe2.AtlasNode.Content);
        if (row != 0)
        {
            // Headline content: row+0x38 → content row; +0x30 is a pointer to the (NUL-terminated UTF-16)
            // display name, e.g. "Powerful Map Boss" / "Trialmaster's Trainee".
            var contentRow = Ptr(row + 0x38);
            if (contentRow != 0)
            {
                var np = Ptr(contentRow + 0x30);
                var nm = np != 0 ? _reader.ReadStringUtf16(np, 64) : "";
                if (LooksLikeName(nm)) tags.Add(nm.Trim());
            }

            // League mechanics: row+0x50 → stats sub-struct; harvest "map_atlas_node_has_<mechanic>" stat ids.
            var stats = Ptr(row + 0x50);
            if (stats != 0)
            {
                Span<byte> sb = stackalloc byte[0x100];
                var n = _reader.TryReadBytes(stats, sb);
                for (var o = 0; o + 8 <= n; o += 8)
                {
                    var p = (nint)System.BitConverter.ToInt64(sb[o..]);
                    if (!IsCanon(p)) continue;
                    const string pre = "map_atlas_node_has_";
                    // The stat id (ASCII) lives at the pointer, or one deref in.
                    var s = ReadAscii(p, 64);
                    if (!s.StartsWith(pre, StringComparison.Ordinal)) { var pp = Ptr(p); s = pp == 0 ? "" : ReadAscii(pp, 64); }
                    if (s.StartsWith(pre, StringComparison.Ordinal))
                    {
                        var mech = TitleCase(s[pre.Length..].Replace('_', ' '));
                        if (mech.Length > 0 && !tags.Contains(mech)) tags.Add(mech);
                    }
                }
            }
        }

        // CONTENT BADGES (node[0][0] children, +0x2C8 → "[Code|Display]"): the boss-TIER badge "Deadly Map
        // Boss" and any other per-node content the headline collapses. Always read (a node can have a badge
        // with a null +0x310 row), de-duped against the headline/mechanic tags above.
        foreach (var bc in BadgeContentsNoLock(el))
            if (!tags.Contains(bc)) tags.Add(bc);

        return (code, map, tags.Count == 0 ? NoTags : tags.ToArray(), meta);
    }

    /// <summary>Read a NUL/garbage-terminated ASCII run at <paramref name="addr"/> (stat ids are ASCII).</summary>
    private string ReadAscii(nint addr, int max)
    {
        Span<byte> b = stackalloc byte[max];
        var n = _reader.TryReadBytes(addr, b);
        var sb = new System.Text.StringBuilder(n);
        for (var i = 0; i < n; i++) { var c = b[i]; if (c is >= 0x20 and < 0x7f) sb.Append((char)c); else break; }
        return sb.ToString();
    }

    private static bool LooksLikeName(string s) => s.Length is >= 3 and <= 64 && s[0] is >= ' ' and < (char)0x7f;

    /// <summary>Title-case each space-separated word ("breach" → "Breach", "boss unique" → "Boss Unique").</summary>
    private static string TitleCase(string s)
    {
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++) parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
        return string.Join(' ', parts);
    }

    private nint EndgameCanvas(nint uiRoot)
    {
        var world = WorldPanel(uiRoot);
        var mapView = ChildAt(world, Poe2.AtlasPanel.MapViewChildIndex);
        return ChildAt(mapView, Poe2.AtlasPanel.EndgameCanvasChildIndex);
    }

    private int _worldPanelIndex = Poe2.AtlasPanel.UiRootChildIndex;
    private long _worldPanelRetryAt;
    private nint _worldPanelRoot;

    private nint WorldPanel(nint uiRoot)
    {
        if (uiRoot == 0) return 0;
        if (uiRoot != _worldPanelRoot)
        {
            _worldPanelRoot = uiRoot;
            _worldPanelIndex = Poe2.AtlasPanel.UiRootChildIndex;
            _worldPanelRetryAt = 0;
        }
        var cached = ChildAt(uiRoot, _worldPanelIndex);
        if (LooksLikeWorldPanel(cached)) return cached;
        var primary = ChildAt(uiRoot, Poe2.AtlasPanel.UiRootChildIndex);
        var now = Environment.TickCount64;
        if (now < _worldPanelRetryAt) return primary;
        _worldPanelRetryAt = now + 1000;
        var count = Math.Min(ChildCount(uiRoot), 512);
        for (var i = 0; i < count; i++)
        {
            var candidate = ChildAt(uiRoot, i);
            if (!LooksLikeWorldPanel(candidate)) continue;
            _worldPanelIndex = i;
            return candidate;
        }
        return primary; // preserve the current path when a future patch changes the shape
    }

    private bool LooksLikeWorldPanel(nint panel) => panel != 0 &&
        ChildCount(panel) == Poe2.AtlasPanel.ExpectedChildCount &&
        ChildAt(ChildAt(panel, Poe2.AtlasPanel.MapViewChildIndex), Poe2.AtlasPanel.EndgameCanvasChildIndex) != 0;

    private int ChildCount(nint element)
    {
        if (element == 0) return 0;
        var first = Ptr(element + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(element + Poe2.UiElement.ChildrenEnd, out var end) || end < first) return 0;
        var bytes = (long)end - first;
        return bytes % IntPtr.Size == 0 && bytes / IntPtr.Size <= 4096 ? (int)(bytes / IntPtr.Size) : 0;
    }

    private nint ChildAt(nint element, int index)
    {
        if (element == 0) return 0;
        var first = Ptr(element + Poe2.UiElement.Children);
        if (first == 0) return 0;
        var slot = first + index * IntPtr.Size;
        if (!_reader.TryReadStruct<nint>(element + Poe2.UiElement.ChildrenEnd, out var end) || slot >= end)
            return 0;
        var panel = Ptr(slot);
        return panel != 0 && Ptr(panel + Poe2.UiElement.Self) == panel ? panel : 0;
    }

    /// <summary>True iff the element and all ancestors (via Parent +0xB8) have the local visible bit set
    /// — i.e. actually shown. Cheap (~6 reads); used to detect "the Atlas screen is open".</summary>
    private bool HierarchicallyVisible(nint el)
    {
        var cur = el; var guard = 0;
        while (cur != 0 && guard++ < 16)
        {
            if (!_reader.TryReadStruct<uint>(cur + Poe2.UiElement.Flags, out var fl)) return false;
            if (((fl >> Poe2.UiElement.FlagVisibleBit) & 1) == 0) return false;
            var par = Ptr(cur + Poe2.UiElement.Parent);
            if (par == cur) break;
            cur = par;
        }
        return true;
    }

    /// <summary>Find the Atlas node class in the Endgame canvas by its distinct signed grid coordinates.</summary>
    private bool DetectNodeClass(nint atlasCanvas)
    {
        var queue = new Queue<nint>(); queue.Enqueue(atlasCanvas);
        var visited = new HashSet<nint>();
        var byVtable = new Dictionary<nint, List<nint>>();
        while (queue.Count > 0 && visited.Count < 200000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el) || Ptr(el + Poe2.UiElement.Self) != el) continue;
            var vt = Ptr(el);
            if (vt != 0) (byVtable.TryGetValue(vt, out var l) ? l : byVtable[vt] = new()).Add(el);
            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last))
            {
                var n = ((long)last - (long)first) / 8;
                if (n is > 0 and <= 16384) for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }
        }
        // Score each candidate vtable on GRID POSITION, not biome or icon size.
        //
        // The previous scorer keyed on biome spread (0..12) plus a ~40×40 icon size. The 2026-09-05
        // league patch killed both: biome at +0x32E is no longer an enum (bytes scatter 0..255) and the
        // icons are now 103×103. With its primary signal dead the scorer fell through to the
        // "max biome-spread" fallback, which picked a 5315-instance decorative class whose grid values
        // collapse to 53 distinct — so the overlay resolved a canvas that was never visible and drew
        // nothing. A detector must never key on a field that can drift to garbage while still reading.
        //
        // GridPos is the durable signature: every atlas node owns a DISTINCT (int,int) map coordinate in
        // a small range. Real class = 512 instances / 512 distinct coords; the impostor = 4678 in-range
        // but only 53 distinct. Ranking by distinct-coordinate count separates them by ~10x.
        nint bestVt = 0; var bestDistinct = 0;
        foreach (var (vt, list) in byVtable)
        {
            if (list.Count < 50) continue;
            var coords = new HashSet<(int, int)>();
            var inRange = 0;
            foreach (var el in list)
            {
                if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out var gx)) continue;
                if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out var gy)) continue;
                if (gx is < -512 or > 512 || gy is < -512 or > 512) continue;
                inRange++; coords.Add((gx, gy));
            }
            // Require the coords to be genuinely per-node, not a handful of repeated values.
            if (inRange < list.Count * 0.5 || coords.Count < 20 || coords.Count < inRange * 0.5) continue;
            if (coords.Count > bestDistinct) { bestDistinct = coords.Count; bestVt = vt; }
        }
        if (bestVt == 0) return false;
        _nodeVtable = bestVt;
        // The node-class elements also appear OUTSIDE the atlas (terrain props / minimap), so the
        // first one's parent isn't necessarily the node canvas. The real atlas canvas is the parent
        // that holds the MOST node-class children — pick that (443 nodes vs a few terrain props).
        var parentCount = new Dictionary<nint, int>();
        foreach (var el in byVtable[bestVt])
        {
            var p = Ptr(el + Poe2.UiElement.Parent);
            if (p != 0) parentCount[p] = parentCount.GetValueOrDefault(p) + 1;
        }
        if (parentCount.Count == 0) return false;
        _nodeCanvas = parentCount.OrderByDescending(k => k.Value).First().Key;

        return _nodeCanvas != 0;
    }
}
