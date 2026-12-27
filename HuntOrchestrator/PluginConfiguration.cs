using System;
using Dalamud.Configuration;
using Dalamud.Plugin;
using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator;

[Serializable]
public sealed class PluginConfiguration : IPluginConfiguration
{
    public int Version { get; set; } = 3;
    public OrchestratorSettings Settings { get; set; } = new();

    [NonSerialized]
    private IDalamudPluginInterface? _pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        _pluginInterface = pluginInterface;
        Settings ??= new OrchestratorSettings();
        var migrated = false;
        if (Version < 2)
        {
            // v2 迁移：野外狩猎默认关闭 AEAssist 4 自动选敌，防止选敌器把目标切到旁边 FATE/小怪
            Settings.EnableAEAssistAutoTarget = false;
            Settings.LockHuntTargetDuringCombat = true;
            Version = 2;
            migrated = true;
        }
        if (Version < 3)
        {
            // v3 迁移：自动进招募改为显式可选项（默认关闭），开启时仅限「本地招募 → 怪物狩猎」
            Settings.EnableAutoPartyFinder = false;
            Version = 3;
            migrated = true;
        }
        var beforeCount = (Settings.ChatPullKeywords?.Count ?? 0) + (Settings.ChatPullExclusionKeywords?.Count ?? 0);
        Settings.EnsureDefaults();
        var afterCount = (Settings.ChatPullKeywords?.Count ?? 0) + (Settings.ChatPullExclusionKeywords?.Count ?? 0);
        // 若自动清理了历史重复词条、配置迁移或首次初始化，立即落盘
        if (migrated || beforeCount != afterCount)
            Save();
    }

    public void Save()
    {
        Settings.EnsureDefaults();
        _pluginInterface?.SavePluginConfig(this);
    }
}
