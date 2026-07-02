using System;
using System.Linq;
using System.Threading.Tasks;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Noggog;

namespace z_floor_Patcher
{
    public class Z_FloorPatcher
    {
        private const float HiddenZ = -30000.0f;
        private const float Epsilon = 0.01f; // 用于浮点数比较的容差
        private const uint PersistentFlagMask = 0x00000400;
        private static readonly FormKey PlayerRef = FormKey.Factory("000014:Skyrim.esm");

        public static async Task<int> Main(string[] args)
        {
            return await SynthesisPipeline.Instance
                .AddPatch<ISkyrimMod, ISkyrimModGetter>(RunPatch)
                .SetTypicalOpen(GameRelease.SkyrimSE, "ZFloorPatcher.esp")
                .Run(args);
        }

        public static void RunPatch(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            Console.WriteLine($"Iterating through placed objects and navmeshes...");

            int ObjCount = 0;
            int NavCount = 0;

            // ==========================================
            // 处理 Placed Object 记录 (规则 1, 2, 3 及 安全规则)
            // ==========================================
            foreach (var OBJContext in state.LoadOrder.PriorityOrder.PlacedObject().WinningContextOverrides(state.LinkCache))
            {
                var record = OBJContext.Record;

                // 提取需要的属性值
                bool isDeleted = record.IsDeleted;
                if (!isDeleted && record.Placement == null) continue;

                bool isInitiallyDisabled = record.SkyrimMajorRecordFlags.HasFlag(SkyrimMajorRecord.SkyrimMajorRecordFlag.InitiallyDisabled);
                // CK会自动将关联了任务别名(Quest Alias)的Reference标记为Persistent
                bool isPersistent = IsPersistent(record);
                bool hasParent = record.EnableParent != null && !record.EnableParent.Reference.IsNull;
                float zPos = record.Placement?.Position.Z ?? 0f;

                bool needsPatching = false;
                bool applyRule1 = false, applyRule2 = false, applyRule3 = false;

                // Rule 3: 如果记录被标记为Deleted，且不是Navmesh（当前在PlacedObject循环里，自然不是）
                if (isDeleted)
                {
                    applyRule3 = true;
                    needsPatching = true;
                }
                else
                {
                    // Rule 1: Initially Disabled + 非持久化 + 无父级引用 + Z轴不等于-30000
                    if (isInitiallyDisabled && !isPersistent && !hasParent && Math.Abs(zPos - HiddenZ) > Epsilon)
                    {
                        applyRule1 = true;
                        needsPatching = true;
                    }
                    // Rule 2: Z轴 <= -30000 且 没有 Initially Disabled 标志
                    else if (zPos <= HiddenZ && !isInitiallyDisabled)
                    {
                        applyRule2 = true;
                        needsPatching = true;
                    }
                }

                // 如果命中了以上任何一条规则，开始应用修改
                if (needsPatching)
                {
                    IPlacedObject ModObj = OBJContext.GetOrAddAsOverride(state.PatchMod);
                    ModObj.Placement ??= new Placement();

                    if (applyRule3)
                    {
                        // 执行 Rule 3: 移除删除标签，添加禁用标签，移动至 -30000
                        ModObj.IsDeleted = false;
                        ModObj.SkyrimMajorRecordFlags |= SkyrimMajorRecord.SkyrimMajorRecordFlag.InitiallyDisabled;
                        ModObj.Placement.Position = new P3Float(ModObj.Placement.Position.X, ModObj.Placement.Position.Y, HiddenZ);
                    }
                    else if (applyRule1)
                    {
                        // 执行 Rule 1: 自动设定位置为 -30000
                        ModObj.Placement.Position = new P3Float(ModObj.Placement.Position.X, ModObj.Placement.Position.Y, HiddenZ);
                    }
                    else if (applyRule2)
                    {
                        // 执行 Rule 2: 赋予 Initially Disabled 标签
                        ModObj.SkyrimMajorRecordFlags |= SkyrimMajorRecord.SkyrimMajorRecordFlag.InitiallyDisabled;
                    }

                    // ==========================================
                    // Security Sync: 为所有被dll修改的引用添加玩家(PlayerRef)作为父级，并反转启动状态
                    // ==========================================
                    ModObj.EnableParent ??= new EnableParent();
                    // 仅无父级引用时才绑定玩家引用: FormID 00000014
                    if (ModObj.EnableParent.Reference.IsNull)
                    {
                        ModObj.EnableParent.Reference.SetTo(PlayerRef);
                    }
                    // 添加 "Set enable state opposite to parent" 标志
                    ModObj.EnableParent.Flags |= EnableParent.Flag.SetEnableStateToOppositeOfParent;

                    ObjCount++;
                }
            }

            // ==========================================
            // 处理 Navmesh 记录 (规则 4)
            // ==========================================
            foreach (var NAVContext in state.LoadOrder.PriorityOrder.NavigationMesh().WinningContextOverrides(state.LinkCache))
            {
                var record = NAVContext.Record;

                // Navmesh没有InitiallyDisabled标签，"被禁用的Navmesh"在底层通常指代被标记为"Deleted"的Navmesh
                bool isDeleted = record.IsDeleted;
                bool hasOutOfBoundsVertex = false;

                if (record.Data != null)
                {
                    // 根据你提供的原代码，寻找低于-30000的越界顶点
                    foreach (var NavVertex in record.Data.Vertices)
                    {
                        if (NavVertex.Z < HiddenZ)
                        {
                            hasOutOfBoundsVertex = true;
                            break;
                        }
                    }
                }

                bool navNeedsPatching = isDeleted || hasOutOfBoundsVertex;

                if (navNeedsPatching)
                {
                    var ModNav = NAVContext.GetOrAddAsOverride(state.PatchMod);

                    // Rule 4: 反删除Navmesh
                    if (ModNav.IsDeleted)
                    {
                        ModNav.IsDeleted = false;
                    }

                    // Rule 4: 将该Navmesh的所有顶点/越界顶点强制归置到-30000
                    if (ModNav.Data != null)
                    {
                        for (int i = 0; i < ModNav.Data.Vertices.Count; i++)
                        {
                            var pt = ModNav.Data.Vertices[i];
                            if (pt.Z < HiddenZ || isDeleted)
                            {
                                P3Float P3 = new(pt.X, pt.Y, HiddenZ);
                                ModNav.Data.Vertices[i] = P3;
                            }
                        }
                    }
                    NavCount++;
                }
            }

            Console.WriteLine($"Patching Complete! {ObjCount} Placed Objects and {NavCount} Navmeshes modified.");
        }

        private static bool IsPersistent(IPlacedObjectGetter record)
        {
            return (record.MajorRecordFlagsRaw & PersistentFlagMask) != 0;
        }
    }
}