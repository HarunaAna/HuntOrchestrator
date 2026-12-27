using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.PartyFinder;

namespace HuntOrchestrator.Services;

/// <summary>
/// F3 怪物狩猎招募板（PF）自动检索与加入服务（可选功能）：
/// - 开启后强制只选择「本地招募（SearchAreaTab = 1 / World）」中的「怪物狩猎（TheHunt）」选项卡；
/// - 严格忽略所有跨服招募（SearchAreaFlags.DataCenter）与非怪物狩猎分类；
/// - 支持 Dry-Run 仅日志模式、满员弹窗自动关闭与下一候选顺延。
/// </summary>
public sealed unsafe class PartyFinderAutomationService : IDisposable
{
    // AgentLookingForGroup.SearchAreaTab: 0 = 跨服招募(DataCenter), 1 = 本地招募(World), 2 = 私密招募(Private)
    private const byte SearchAreaTabLocalWorld = 1;

    // DutyCategory.TheHunt (1 << 11 = 2048) 对应的分类索引
    private const byte CategoryTabTheHunt = 11;

    private readonly IPartyFinderGui _partyFinderGui;
    private readonly IPlayerState _playerState;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    private readonly object _lock = new();
    private readonly Dictionary<ulong, PartyFinderListingSnapshot> _listings = new();
    private readonly HashSet<ulong> _attemptedListingIds = [];
    private IReadOnlyList<PartyFinderCandidateResult> _lastEvaluated = Array.Empty<PartyFinderCandidateResult>();

    private bool _active;
    private bool _localHuntTabRequested;
    private DateTime _searchStartedUtc;
    private DateTime _lastBatchUpdatedUtc;
    private DateTime _lastUiActionUtc;
    private DateTime _lastTabEnsureUtc;
    private ulong _currentCandidateListingId;

    public IReadOnlyList<PartyFinderCandidateResult> LastEvaluatedCandidates
    {
        get { lock (_lock) return _lastEvaluated; }
    }

    public int CachedListingCount
    {
        get { lock (_lock) return _listings.Count; }
    }

    public PartyFinderAutomationService(
        IPartyFinderGui partyFinderGui,
        IPlayerState playerState,
        IGameGui gameGui,
        IPluginLog log)
    {
        _partyFinderGui = partyFinderGui;
        _playerState = playerState;
        _gameGui = gameGui;
        _log = log;
        _partyFinderGui.ReceiveListing += OnReceiveListing;
    }

    private void OnReceiveListing(IPartyFinderListing listing, IPartyFinderListingEventArgs args)
    {
        try
        {
            var isHunt = listing.Category == DutyCategory.TheHunt;
            var hasPassword = listing.SearchArea.HasFlag(SearchAreaFlags.Private);
            var isCrossWorld = listing.SearchArea.HasFlag(SearchAreaFlags.DataCenter);
            var currentPlayerWorldId = _playerState.IsLoaded ? _playerState.CurrentWorld.RowId : 0u;
            var listingWorldId = listing.CurrentWorld.RowId;

            // 仅本地招募（非 DataCenter 跨服招募，且若已知当前世界则需同服）才标记为 IsLocalWorld = true
            var isLocalWorld = !isCrossWorld &&
                               (listing.SearchArea.HasFlag(SearchAreaFlags.World) ||
                                currentPlayerWorldId == 0 ||
                                listingWorldId == 0 ||
                                listingWorldId == currentPlayerWorldId);

            var snapshot = new PartyFinderListingSnapshot(
                ListingId: listing.Id,
                LeaderName: listing.Name.TextValue,
                Description: listing.Description.TextValue,
                CategoryName: listing.Category.ToString(),
                IsHuntCategory: isHunt,
                IsPasswordProtected: hasPassword,
                SlotsFilled: listing.SlotsFilled,
                SlotsAvailable: Math.Max(0, listing.SlotsAvailable - listing.SlotsFilled),
                SecondsRemaining: listing.SecondsRemaining,
                HomeWorldId: listing.HomeWorld.RowId,
                IsLocalWorld: isLocalWorld,
                CurrentWorldId: listingWorldId);

            lock (_lock)
            {
                if (args.BatchNumber == 0 && (DateTime.UtcNow - _lastBatchUpdatedUtc).TotalMilliseconds > 500)
                {
                    _listings.Clear();
                }

                _listings[listing.Id] = snapshot;
                _lastBatchUpdatedUtc = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "解析招募板条目失败");
        }
    }

    public void BeginJoin(HuntTarget target, OrchestratorSettings settings)
    {
        lock (_lock)
        {
            _active = true;
            _localHuntTabRequested = false;
            _searchStartedUtc = DateTime.UtcNow;
            _attemptedListingIds.Clear();
            _listings.Clear();
            _currentCandidateListingId = 0;
            _lastUiActionUtc = DateTime.MinValue;
            _lastTabEnsureUtc = DateTime.MinValue;
        }

        TryEnsureLocalHuntTabSelected();
    }

    public PartyFinderJoinStatus Poll(HuntTarget target, OrchestratorSettings settings, out string detail)
    {
        detail = string.Empty;
        if (!_active)
            return PartyFinderJoinStatus.NotStarted;

        var now = DateTime.UtcNow;

        // 持续确保招募板停留在「本地招募 → 怪物狩猎」选项卡（窗口刚打开时延迟一两帧再切页最稳）
        if ((now - _lastTabEnsureUtc).TotalMilliseconds >= 600 && !IsOnLocalHuntTab())
        {
            _lastTabEnsureUtc = now;
            TryEnsureLocalHuntTabSelected();
        }

        // 自动检测并关闭“队伍已满 / 无法加入”弹窗
        if (!settings.DryRunPartyFinder && TryDismissErrorPopup())
        {
            if (_currentCandidateListingId != 0)
            {
                lock (_lock) _attemptedListingIds.Add(_currentCandidateListingId);
                _currentCandidateListingId = 0;
            }
            detail = "检测到招募已满/弹窗，已自动关闭并尝试下一本地狩猎候选";
            return PartyFinderJoinStatus.Searching;
        }

        List<PartyFinderListingSnapshot> snapshotList;
        lock (_lock)
        {
            snapshotList = _listings.Values.ToList();
        }

        var evaluated = PartyFinderFilter.EvaluateListings(snapshotList, target, settings);
        lock (_lock) _lastEvaluated = evaluated;

        var elapsed = (now - _searchStartedUtc).TotalSeconds;
        var localHuntCount = snapshotList.Count(x => x.IsLocalWorld && x.IsHuntCategory);
        if (localHuntCount == 0 && elapsed < 2.2)
        {
            detail = "正在切换至「本地招募 → 怪物狩猎」并等待列表刷新...";
            return PartyFinderJoinStatus.Searching;
        }

        PartyFinderCandidateResult? nextCandidate;
        lock (_lock)
        {
            nextCandidate = evaluated.FirstOrDefault(c => c.Accepted && !_attemptedListingIds.Contains(c.Listing.ListingId));
        }

        if (settings.DryRunPartyFinder)
        {
            var acceptedCount = evaluated.Count(c => c.Accepted);
            if (nextCandidate is not null)
            {
                detail = $"[Dry-Run/本地狩猎] 命中 {acceptedCount} 条本地狩猎招募，最佳候选：{nextCandidate.Listing.LeaderName} ({nextCandidate.Listing.SlotsFilled}/8) - {nextCandidate.Reason}";
                _log.Information(detail);
            }
            else
            {
                detail = $"[Dry-Run/本地狩猎] 本地狩猎招募共 {localHuntCount} 条（总回调 {snapshotList.Count} 条），无符合条件队伍";
                _log.Information(detail);
            }
            return PartyFinderJoinStatus.DryRunCompleted;
        }

        if (nextCandidate is null)
        {
            detail = $"本地怪物狩猎选项卡已扫描 {localHuntCount} 条，暂无合适候选，继续等待...";
            return PartyFinderJoinStatus.Searching;
        }

        if ((now - _lastUiActionUtc).TotalMilliseconds < 900)
        {
            detail = $"正在尝试加入本地狩猎队 {nextCandidate.Listing.LeaderName} ({nextCandidate.Listing.SlotsFilled}/8)...";
            return PartyFinderJoinStatus.Searching;
        }

        _lastUiActionUtc = now;

        if (_currentCandidateListingId != nextCandidate.Listing.ListingId)
        {
            _currentCandidateListingId = nextCandidate.Listing.ListingId;
            TryShowListingDetail(_currentCandidateListingId);
            detail = $"打开本地狩猎招募详情：{nextCandidate.Listing.LeaderName} ({nextCandidate.Listing.SlotsFilled}/8)";
            return PartyFinderJoinStatus.Searching;
        }

        if (TryClickJoinOnDetailAddon())
        {
            lock (_lock) _attemptedListingIds.Add(_currentCandidateListingId);
            detail = $"已点击加入本地狩猎招募：{nextCandidate.Listing.LeaderName}，等待入队确认...";
        }
        else
        {
            TryShowListingDetail(_currentCandidateListingId);
            detail = $"重试打开本地狩猎招募详情：{nextCandidate.Listing.LeaderName}";
        }

        return PartyFinderJoinStatus.Searching;
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _active = false;
            _localHuntTabRequested = false;
            _currentCandidateListingId = 0;
        }
    }

    public void EvaluatePreviewNow(HuntTarget? target, OrchestratorSettings settings)
    {
        if (target is null) return;
        List<PartyFinderListingSnapshot> snapshotList;
        lock (_lock) snapshotList = _listings.Values.ToList();
        var evaluated = PartyFinderFilter.EvaluateListings(snapshotList, target, settings);
        lock (_lock) _lastEvaluated = evaluated;
    }

    private bool IsOnLocalHuntTab()
    {
        try
        {
            var agent = AgentLookingForGroup.Instance();
            if (agent == null || !agent->IsAgentActive())
                return false;
            return agent->SearchAreaTab == SearchAreaTabLocalWorld && agent->CategoryTab == CategoryTabTheHunt;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 强制打开招募板并只切到「本地招募（SearchAreaTab = 1 / World）」中的「怪物狩猎（TheHunt）」选项卡。
    /// </summary>
    private void TryEnsureLocalHuntTabSelected()
    {
        try
        {
            var agent = AgentLookingForGroup.Instance();
            if (agent == null) return;

            if (!agent->IsAgentActive())
            {
                agent->Show();
            }

            var addonPtr = _gameGui.GetAddonByName("LookingForGroup", 1);
            if (!addonPtr.IsNull)
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon != null && addon->IsVisible)
                {
                    // 1) 若不在「本地招募 (World, index=1)」选项卡，先切换至本地招募
                    if (agent->SearchAreaTab != SearchAreaTabLocalWorld)
                    {
                        var areaValues = stackalloc AtkValue[2];
                        areaValues[0].SetInt(19); // SearchAreaTab 切换回调
                        areaValues[1].SetInt(SearchAreaTabLocalWorld);
                        addon->FireCallback(2, areaValues);

                        lock (_lock) _listings.Clear();
                    }

                    // 2) 切换并请求「怪物狩猎 (TheHunt)」分类列表
                    if (agent->CategoryTab != CategoryTabTheHunt || !_localHuntTabRequested)
                    {
                        _localHuntTabRequested = true;
                        agent->RequestCategoryListings(CategoryTabTheHunt);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "切换至本地招募-怪物狩猎选项卡时触发兼容保护");
        }
    }

    private void TryShowListingDetail(ulong listingId)
    {
        try
        {
            var agent = AgentLookingForGroup.Instance();
            if (agent != null)
            {
                agent->OpenListing(listingId);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "打开招募详情 {ListingId} 失败", listingId);
        }
    }

    private bool TryClickJoinOnDetailAddon()
    {
        try
        {
            var detailPtr = _gameGui.GetAddonByName("LookingForGroupDetail", 1);
            if (detailPtr.IsNull) return false;
            var addon = (AtkUnitBase*)detailPtr.Address;
            if (addon == null || !addon->IsVisible) return false;

            var values = stackalloc AtkValue[1];
            values[0].SetInt(0);
            addon->FireCallback(1, values, true);
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "点击招募详情加入按钮失败");
            return false;
        }
    }

    private bool TryDismissErrorPopup()
    {
        try
        {
            var okPtr = _gameGui.GetAddonByName("SelectOk", 1);
            if (okPtr.IsNull) return false;
            var addon = (AtkUnitBase*)okPtr.Address;
            if (addon == null || !addon->IsVisible) return false;

            var values = stackalloc AtkValue[1];
            values[0].SetInt(0);
            addon->FireCallback(1, values, true);
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "关闭 SelectOk 提示弹窗失败");
            return false;
        }
    }

    public void Dispose()
    {
        _partyFinderGui.ReceiveListing -= OnReceiveListing;
    }
}
