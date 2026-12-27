using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using Lumina.Excel.Sheets;

namespace HuntOrchestrator.Services;

public sealed record AetheryteEntry(uint AetheryteId, byte SubIndex, uint TerritoryId, Vector2 MapCoords, string Name);

public sealed record NotoriousMonsterInfo(uint BNpcNameId, string Name, HuntRank Rank, uint TerritoryId);

/// <summary>
/// 封装 Lumina Excel 数据查询：服务器名/ID 映射、地区名、精确地图坐标换算（含 OffsetX/OffsetY 与 MapLinkPayload）、
/// 最近以太之光规划，以及全图恶名精英（NotoriousMonster）权威索引。
/// </summary>
public sealed class GameDataService
{
    private readonly record struct MapMeta(ushort SizeFactor, short OffsetX, short OffsetY);

    private readonly IDataManager _dataManager;
    private readonly IAetheryteList _aetheryteList;
    private readonly IPluginLog _log;

    private readonly Dictionary<uint, string> _worldIdToName = new();
    private readonly Dictionary<string, uint> _worldNameToId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _territoryNames = new();
    private readonly Dictionary<uint, uint> _territoryToMapId = new();
    private readonly Dictionary<uint, MapMeta> _mapMeta = new();
    private readonly Dictionary<uint, List<AetheryteEntry>> _territoryAetherytes = new();
    private readonly Dictionary<uint, List<NotoriousMonsterInfo>> _territoryNotoriousMonsters = new();
    private readonly Dictionary<uint, NotoriousMonsterInfo> _notoriousByBNpcNameId = new();

    // 7.0 黄金的遗产 (7S) 与 6.0 晓月精确以太之光坐标兜底表，确保最近水晶计算准确
    private static readonly AetheryteEntry[] CuratedAetherytes =
    [
        // 7.0 Dawntrail (7S)
        new(200, 0, 1187, new(27.8f, 13.0f), "瓦丘恩佩罗"),
        new(201, 0, 1187, new(30.3f, 33.9f), "沃拉尔的回声"),
        new(202, 0, 1188, new(17.7f, 12.1f), "奥克·哈努"),
        new(203, 0, 1188, new(31.7f, 25.4f), "土陶飞瀑"),
        new(204, 0, 1188, new(11.6f, 27.6f), "多鸟之里"),
        new(238, 0, 1188, new(36.6f, 16.8f), "朋友之灯"),
        new(205, 0, 1189, new(13.2f, 12.9f), "伊克布拉夏"),
        new(206, 0, 1189, new(35.3f, 31.8f), "马穆克"),
        new(207, 0, 1190, new(28.8f, 30.7f), "胡萨塔伊驿站"),
        new(208, 0, 1190, new(15.3f, 19.3f), "谢申内青磷泉"),
        new(209, 0, 1190, new(27.1f, 10.2f), "梅瓦黑亚宗"),
        new(210, 0, 1191, new(31.2f, 25.4f), "亚苏拉尼避雷驿站"),
        new(211, 0, 1191, new(16.7f, 10.0f), "外卡站"),
        new(212, 0, 1191, new(16.6f, 23.7f), "电哨站"),
        new(213, 0, 1192, new(21.0f, 37.2f), "莱诺特的节点"),
        new(214, 0, 1192, new(34.0f, 16.0f), "风之记忆节点"),
        new(215, 0, 1192, new(16.1f, 13.5f), "水之记忆节点"),
        // 6.0 Endwalker (6S)
        new(166, 0, 956, new(30.3f, 11.9f), "阿刻戎"),
        new(167, 0, 956, new(21.6f, 20.5f), "小萨雷安"),
        new(168, 0, 956, new(6.9f, 27.5f), "无路"),
        new(169, 0, 957, new(25.4f, 34.0f), "新港"),
        new(170, 0, 957, new(10.9f, 22.2f), "代米尔遗烈乡"),
        new(171, 0, 957, new(29.5f, 16.5f), "帕拉卡之里"),
        new(172, 0, 958, new(13.3f, 31.0f), "碎璃营地"),
        new(173, 0, 958, new(31.8f, 17.9f), "第三站"),
        new(174, 0, 959, new(10.1f, 34.5f), "泪湾"),
        new(175, 0, 959, new(21.5f, 12.1f), "最佳威兔洞"),
        new(179, 0, 960, new(10.5f, 26.8f), "蕾亚·塔拉"),
        new(180, 0, 960, new(22.6f, 8.3f), "伊亚之里"),
        new(181, 0, 960, new(31.2f, 28.1f), "奥密克戎基地"),
        new(176, 0, 961, new(24.6f, 24.0f), "醒悟天测园"),
        new(177, 0, 961, new(8.7f, 32.3f), "十二奇园"),
        new(178, 0, 961, new(10.8f, 17.0f), "创造院"),
    ];

    public IReadOnlyDictionary<string, uint> WorldNameToId => _worldNameToId;

    public GameDataService(IDataManager dataManager, IAetheryteList aetheryteList, IPluginLog log)
    {
        _dataManager = dataManager;
        _aetheryteList = aetheryteList;
        _log = log;
        BuildCaches();
    }

    private void BuildCaches()
    {
        try
        {
            var worldSheet = _dataManager.GetExcelSheet<World>();
            if (worldSheet is not null)
            {
                var lockedCnWorldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in worldSheet)
                {
                    var name = row.Name.ToString();
                    if (row.RowId == 0 || string.IsNullOrWhiteSpace(name)) continue;
                    var dcName = row.DataCenter.ValueNullable?.Name.ToString() ?? string.Empty;
                    var isRealCnDc = row.IsPublic && CnWorldCatalog.ToDataCenterFlag(dcName) != CnDataCenterFlags.None;

                    _worldIdToName[row.RowId] = name;

                    if (isRealCnDc)
                    {
                        _worldNameToId[name] = row.RowId;
                        lockedCnWorldNames.Add(name);
                        CnWorldCatalog.RegisterRuntimeWorld(row.RowId, name, dcName);
                    }
                    else if (!lockedCnWorldNames.Contains(name) && (row.IsPublic || !_worldNameToId.ContainsKey(name)))
                    {
                        _worldNameToId[name] = row.RowId;
                    }
                }
            }

            var mapSheet = _dataManager.GetExcelSheet<Map>();
            if (mapSheet is not null)
            {
                foreach (var map in mapSheet)
                {
                    if (map.RowId == 0) continue;
                    _mapMeta[map.RowId] = new MapMeta(map.SizeFactor, map.OffsetX, map.OffsetY);
                }
            }

            var territorySheet = _dataManager.GetExcelSheet<TerritoryType>();
            if (territorySheet is not null)
            {
                foreach (var t in territorySheet)
                {
                    if (t.RowId == 0) continue;
                    var place = t.PlaceName.ValueNullable?.Name.ToString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(place))
                        _territoryNames[t.RowId] = place;
                    if (t.Map.RowId != 0)
                        _territoryToMapId[t.RowId] = t.Map.RowId;

                    // 收集本图权威恶名精英（B / A / S / SS）列表，用于不依赖怪名的精确对象表识别
                    var nmTerritory = t.NotoriousMonsterTerritory.ValueNullable;
                    if (nmTerritory is not null)
                    {
                        foreach (var nmRef in nmTerritory.Value.NotoriousMonsters)
                        {
                            var nm = nmRef.ValueNullable;
                            if (nm is null) continue;
                            var bNpcNameId = nm.Value.BNpcName.RowId;
                            if (bNpcNameId == 0) continue;
                            var mobName = nm.Value.BNpcName.ValueNullable?.Singular.ToString() ?? string.Empty;
                            var rank = nm.Value.Rank switch
                            {
                                1 => HuntRank.B,
                                2 => HuntRank.A,
                                3 => SSCatalog.IsSSBossId(bNpcNameId) || SSCatalog.IsSSMinionId(bNpcNameId) ? HuntRank.SS : HuntRank.S,
                                _ => HuntRank.Unknown,
                            };

                            var entry = new NotoriousMonsterInfo(bNpcNameId, mobName, rank, t.RowId);
                            if (!_territoryNotoriousMonsters.TryGetValue(t.RowId, out var list))
                            {
                                list = [];
                                _territoryNotoriousMonsters[t.RowId] = list;
                            }
                            if (!list.Any(x => x.BNpcNameId == bNpcNameId))
                                list.Add(entry);
                            _notoriousByBNpcNameId.TryAdd(bNpcNameId, entry);
                        }
                    }
                }
            }

            // 补全全部 5.0/6.0/7.0 SS 本体到索引（部分 SS 未挂在 NotoriousMonsterTerritory 中）
            foreach (var z in SSCatalog.Zones)
            {
                var boss = new NotoriousMonsterInfo(z.BossNameId, z.BossName, HuntRank.SS, z.TerritoryId);
                if (!_territoryNotoriousMonsters.TryGetValue(z.TerritoryId, out var list))
                {
                    list = [];
                    _territoryNotoriousMonsters[z.TerritoryId] = list;
                }
                if (!list.Any(x => x.BNpcNameId == z.BossNameId))
                    list.Add(boss);
                _notoriousByBNpcNameId.TryAdd(z.BossNameId, boss);
            }

            BuildAetheryteCache();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "初始化 Lumina 地图、恶名精英与以太之光缓存时发生部分异常");
        }
    }

    private void BuildAetheryteCache()
    {
        var aetheryteSheet = _dataManager.GetExcelSheet<Aetheryte>();
        var markerSheet = _dataManager.GetSubrowExcelSheet<MapMarker>();
        if (aetheryteSheet is null) return;

        var aetheryteMarkerCoords = new Dictionary<uint, Vector2>();
        if (markerSheet is not null)
        {
            foreach (var group in markerSheet)
            {
                foreach (var marker in group)
                {
                    if (marker.DataType == 3 && marker.DataKey.RowId != 0)
                    {
                        var mapCoordX = ConvertMarkerCoordToMap(marker.X, 100);
                        var mapCoordY = ConvertMarkerCoordToMap(marker.Y, 100);
                        aetheryteMarkerCoords[marker.DataKey.RowId] = new Vector2(mapCoordX, mapCoordY);
                    }
                }
            }
        }

        foreach (var row in aetheryteSheet)
        {
            if (row.RowId == 0 || !row.IsAetheryte) continue;
            var territoryId = row.Territory.RowId;
            if (territoryId == 0) continue;

            var name = row.PlaceName.ValueNullable?.Name.ToString() ?? $"Aetheryte#{row.RowId}";
            var mapId = row.Map.RowId != 0 ? row.Map.RowId : GetMapId(territoryId);
            var sizeFactor = GetMapSizeFactor(mapId);

            var coords = aetheryteMarkerCoords.TryGetValue(row.RowId, out var raw100)
                ? RescaleFrom100(raw100, sizeFactor)
                : new Vector2(21f, 21f);

            if (!_territoryAetherytes.TryGetValue(territoryId, out var list))
            {
                list = [];
                _territoryAetherytes[territoryId] = list;
            }
            list.Add(new AetheryteEntry(row.RowId, 0, territoryId, coords, name));
        }

        foreach (var curated in CuratedAetherytes)
        {
            if (!_territoryAetherytes.TryGetValue(curated.TerritoryId, out var list))
            {
                list = [];
                _territoryAetherytes[curated.TerritoryId] = list;
            }

            var idx = list.FindIndex(a => a.AetheryteId == curated.AetheryteId);
            if (idx >= 0)
                list[idx] = curated with { Name = string.IsNullOrWhiteSpace(list[idx].Name) ? curated.Name : list[idx].Name };
            else
                list.Add(curated);
        }
    }

    public string GetWorldName(uint worldId) =>
        _worldIdToName.TryGetValue(worldId, out var name) ? name : $"World#{worldId}";

    public string GetZoneName(uint territoryId) =>
        _territoryNames.TryGetValue(territoryId, out var name) ? name : $"Zone#{territoryId}";

    public uint GetMapId(uint territoryId) =>
        _territoryToMapId.TryGetValue(territoryId, out var mapId) ? mapId : 0;

    public ushort GetMapSizeFactor(uint mapId) =>
        _mapMeta.TryGetValue(mapId, out var m) && m.SizeFactor > 0 ? m.SizeFactor : (ushort)100;

    public IReadOnlyList<string> GetNotoriousMonsterNames(uint territoryId)
    {
        if (!_territoryNotoriousMonsters.TryGetValue(territoryId, out var list) || list.Count == 0)
            return Array.Empty<string>();
        return list.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => m.Name).ToArray();
    }

    public bool TryGetNotoriousMonster(uint bNpcNameId, out NotoriousMonsterInfo info) =>
        _notoriousByBNpcNameId.TryGetValue(bNpcNameId, out info!);

    public AetheryteEntry? FindAetheryteByNameOrNearest(uint territoryId, Vector2 mapCoords, string? preferredAetheryteName)
    {
        if (!string.IsNullOrWhiteSpace(preferredAetheryteName))
        {
            var needle = preferredAetheryteName.Trim();
            var attunedIds = GetAttunedAetheryteIds();

            if (territoryId != 0 && _territoryAetherytes.TryGetValue(territoryId, out var zoneList) && zoneList.Count > 0)
            {
                var exactAttuned = zoneList.FirstOrDefault(a =>
                    (attunedIds.Count == 0 || attunedIds.Contains(a.AetheryteId)) &&
                    (a.Name.Equals(needle, StringComparison.OrdinalIgnoreCase) ||
                     a.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                     needle.Contains(a.Name, StringComparison.OrdinalIgnoreCase)));
                if (exactAttuned is not null)
                    return exactAttuned;
            }

            // 跨图按水晶名称兜底匹配（如车头只写了“奥斯塔尔严命城大水晶”未写地图名）
            foreach (var list in _territoryAetherytes.Values)
            {
                var match = list.FirstOrDefault(a =>
                    (attunedIds.Count == 0 || attunedIds.Contains(a.AetheryteId)) &&
                    (a.Name.Equals(needle, StringComparison.OrdinalIgnoreCase) ||
                     a.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)));
                if (match is not null)
                    return match;
            }
        }

        return territoryId != 0 ? FindNearestAetheryte(territoryId, mapCoords) : null;
    }

    private HashSet<uint> GetAttunedAetheryteIds()
    {
        var attunedIds = new HashSet<uint>();
        try
        {
            foreach (var item in _aetheryteList)
            {
                if (item.AetheryteId != 0)
                    attunedIds.Add(item.AetheryteId);
            }
        }
        catch
        {
            // 忽略过图瞬间列表刷新异常
        }
        return attunedIds;
    }

    public AetheryteEntry? FindNearestAetheryte(uint territoryId, Vector2 mapCoords)
    {
        if (!_territoryAetherytes.TryGetValue(territoryId, out var list) || list.Count == 0)
            return null;

        // 优先从当前角色已共鸣的以太之光（IAetheryteList）中选择最近的一座，避免选中未共鸣水晶导致 Teleport 返回 false
        var attunedIds = new HashSet<uint>();
        try
        {
            foreach (var item in _aetheryteList)
            {
                if (item.TerritoryId == territoryId && item.AetheryteId != 0)
                    attunedIds.Add(item.AetheryteId);
            }
        }
        catch
        {
            // 忽略过图瞬间列表刷新异常
        }

        var candidates = attunedIds.Count > 0
            ? list.Where(a => attunedIds.Contains(a.AetheryteId)).ToList()
            : list;
        if (candidates.Count == 0)
            candidates = list;

        if (candidates.Count == 1)
            return candidates[0];

        return candidates.OrderBy(a => Vector2.DistanceSquared(a.MapCoords, mapCoords)).First();
    }

    public AetheryteEntry? FindCloserAetheryteInSameZone(
        uint territoryId,
        Vector3 playerWorldPos,
        Vector2 targetMapCoords,
        float minAdvantageCoords)
    {
        var nearest = FindNearestAetheryte(territoryId, targetMapCoords);
        if (nearest is null)
            return null;

        var mapId = GetMapId(territoryId);
        var playerMapCoords = WorldToMapCoords(mapId, playerWorldPos);
        var playerDist = Vector2.Distance(playerMapCoords, targetMapCoords);
        var crystalDist = Vector2.Distance(nearest.MapCoords, targetMapCoords);
        return playerDist > crystalDist + minAdvantageCoords ? nearest : null;
    }

    /// <summary>
    /// 使用 Dalamud 原生 MapLinkPayload (含准确 SizeFactor + OffsetX/Y) 将游戏内地图坐标 (X, Y) 换算为世界平面坐标 (X, Z)。
    /// </summary>
    public Vector2 MapCoordsToWorldXZ(uint territoryId, uint mapId, Vector2 mapCoords)
    {
        var effectiveMapId = mapId != 0 ? mapId : GetMapId(territoryId);
        if (territoryId != 0 && effectiveMapId != 0)
        {
            try
            {
                var link = new MapLinkPayload(territoryId, effectiveMapId, mapCoords.X, mapCoords.Y);
                return new Vector2(link.RawX / 1000f, link.RawY / 1000f);
            }
            catch
            {
                // 回退到精确公式计算
            }
        }

        var meta = _mapMeta.TryGetValue(effectiveMapId, out var m) ? m : new MapMeta(100, 0, 0);
        var scale = (meta.SizeFactor > 0 ? meta.SizeFactor : 100) / 100f;
        var worldX = ((mapCoords.X - 1f) * 50f / scale) - (1024f / scale) - meta.OffsetX;
        var worldZ = ((mapCoords.Y - 1f) * 50f / scale) - (1024f / scale) - meta.OffsetY;
        return new Vector2(worldX, worldZ);
    }

    public Vector2 WorldToMapCoords(uint mapId, Vector3 worldPos)
    {
        var meta = _mapMeta.TryGetValue(mapId, out var m) ? m : new MapMeta(100, 0, 0);
        var scale = (meta.SizeFactor > 0 ? meta.SizeFactor : 100) / 100f;
        var mapX = (41f / scale) * (((worldPos.X + meta.OffsetX) * scale + 1024f) / 2048f) + 1f;
        var mapY = (41f / scale) * (((worldPos.Z + meta.OffsetY) * scale + 1024f) / 2048f) + 1f;
        return new Vector2(mapX, mapY);
    }

    private static float ConvertMarkerCoordToMap(short markerCoord, ushort sizeFactor)
    {
        var scale = sizeFactor / 100f;
        return (41f / scale) * (markerCoord / 2048f) + 1f;
    }

    private static Vector2 RescaleFrom100(Vector2 coordsAt100, ushort targetSizeFactor)
    {
        if (targetSizeFactor == 0 || targetSizeFactor == 100)
            return coordsAt100;
        var scale = targetSizeFactor / 100f;
        var normX = (coordsAt100.X - 1f) / 41f;
        var normY = (coordsAt100.Y - 1f) / 41f;
        return new Vector2((41f / scale) * normX + 1f, (41f / scale) * normY + 1f);
    }
}
