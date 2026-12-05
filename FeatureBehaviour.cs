using System;
using System.Collections.Generic;
using System.Reflection;
using Coatsink.Common;
using HarmonyLib;
using UnityEngine;

namespace BetterKingdom
{
    /// <summary>
    /// 功能实现：钱袋/国库联动、墙体内部守墙修正、摇铃立即上船。
    /// 设置窗口只负责开关状态，本文件负责这些功能的运行时逻辑与 Harmony 补丁。
    /// </summary>
    public class FeatureBehaviour : MonoBehaviour
    {
        // 注：构建链为 .NET SDK 6（最高 C# 10），请勿使用主构造函数/集合表达式等 C# 12 语法
        public FeatureBehaviour(IntPtr ptr) : base(ptr) { }

        // ---- 周期刷新总体节奏 ----
        // 设计原则：安全相关（怪物检测）保持较高频率；纯显示/纠正类任务降频；
        // 所有重型任务共用 TryReserveHeavySlot 的本帧唯一槽位，且相邻两个重型任务之间至少空一帧，
        // 把全场景扫描/大集合遍历摊平到多帧，避免同一帧叠多个重活造成偶发卡顿。
        private const float CacheInterval = 0.5f;            // 玩家/城堡/税官缓存刷新间隔（数值变化慢，2Hz 足够）
        private const float HeavyInterval = 3f;              // 墙体/守卫槽修正间隔（纠错类，不需要 2 秒一次）
        private const float WallBoundsScanInterval = 5f;     // 墙体边界重建间隔（仅供弓箭手守墙纠错使用）
        private const float SafetyBoundsScanInterval = 0.5f; // 避怪距离参照的城墙边界刷新间隔（建墙后尽快生效）
        private const float FleeEnemyScanInterval = 0.3f;    // 避怪强制判定的敌人扫描间隔（ShouldFlee 热路径只查这份缓存）
        private const float WallQueueClampInterval = 1f;     // 禁用排队时复钳间隔（分配补丁已即时复钳，这里只做兜底）
        private const float WorkBalanceInterval = 1f;        // 排队工作就近改派检测间隔（改派晚 1 秒无感知）
        private const float WorkBalanceMargin = 0.5f;       // 就近改派的最小距离优势，避免频繁来回改派
        private const int PurseMaxCoins = 38;        // 钱袋容量上限（钻石占 3 金币位，有效金币上限 = 38 - 3×钻石数）
        internal const int DailyInterestCap = 100;   // 税官每日利息上限（原版预制体 maxInterest=8）
        private const float PayHoldThreshold = 0.35f; // 长按判定阈值（秒），短点击不触发取款
        private const float BankerScanInterval = 3f;    // 银行家（税官）场景查找最小间隔（全场景遍历，两个组件共用一份缓存）
        private const float StationSideCheckInterval = 2f;  // 传送门被毁后的驻守侧改派检测间隔（只在单侧无门时才有写操作）
        private const int HeavySlotGapFrames = 1;           // 两个重型任务之间至少空出的帧数
        private const float InitialFleeRange = 6f;      // 避怪距离兜底值：与游戏原生 Worker/Archer.fleeRange 一致（连主城都取不到时才用）
        private const float FleeRangeWallFactor = 1.2f; // 避怪距离 = 自身距该侧城墙外沿的距离 × 此系数；已在墙内则置 0
        private const float ShelterArriveMargin = 0.5f;  // 回城驻守时判定“已到驻守点”的 X 轴误差（小于它就停止重设目标）
        private const int WorkerBehaviourShelter = 1;    // Worker 状态机 Shelter：游戏原生驻守（蹲城墙内侧）
        private const float ShelterGoalTolerance = 0.75f; // 回城驻守时目标点偏差超过它才重设，避免每帧反复写 Mover 造成抖动
        private const float PlayerRunSpeedBoostRatio = 1.5f; // 玩家奔跑速度提升比例：按当前坐骑基础奔跑速度 ×1.5（+50%）

        private Player _cachedPlayer;
        private Player _cachedPlayer2;
        private Castle _cachedCastle;
        private Banker _cachedBanker;
        // 银行家（税官）全局缓存：本组件与地图覆盖层共用一份，场景查找按 BankerScanInterval 限频
        private static Banker _sharedBanker;
        private static int _sharedBankerKingdomId = -1;
        private static float _nextBankerScan;
        private static bool _isMenuOpen;
        private float _payHoldStartP1 = -1f, _payHoldStartP2 = -1f;
        private float _nextCacheRefresh, _nextHeavyWork, _nextWallQueueClamp;
        private static float _nextWallBoundsScan;              // 墙体边界下一次重建时刻（弓箭手纠错）
        private static float _nextSafetyBoundsScan;            // 城墙边界/避怪距离的下一次刷新时刻
        private static float _nextFleeEnemyScan;               // 下一次危险敌人扫描时刻（供 ShouldFlee 强制补丁使用）
        private static readonly List<float> _fleeEnemyX = new(); // 危险敌人世界X缓存（仅X轴，与原生避怪比较口径一致；RefreshFleeEnemies 内排序供二分查找）
        internal static readonly HashSet<int> _stickyFleeArchers = new(); // 已触发避怪的弓箭手实例ID：逻辑与工人避怪粘滞相同
        // 敌人分侧缓存：RefreshFleeEnemies 时按主城位置统计一次，ShouldFlee 热路径 O(1) 查询，
        // 避免每个单位每帧都读一次主城坐标并遍历全部敌人。
        private static bool _fleeSideCacheValid;
        private static bool _fleeSideHasCastle;
        private static float _fleeSideDivider;
        private static bool _fleeHasEnemyLeft, _fleeHasEnemyRight;
        // 正在回城驻守的工人（键=实例ID）：有工作的保留 _queuedWork 与工作位占用，逐帧把 Mover 目标钉在
        // 驻守点上（奔跑速度），直到该侧进攻怪物清零后恢复暂停掉的工作；没工作的也纳入同一套驻守控制。
        private static readonly Dictionary<int, ShelterWorkerState> _shelterWorkers = new();
        private static readonly List<int> _shelterRemoveBuffer = new();   // 逐帧清理驻守列表时复用的移除缓冲
        // 回城队伍分界线缓存：每帧最多遍历一次驻守工人，避免 ShouldJoinShelter 对每个工人
        // 再遍历一遍全部驻守工人（原实现是 O(工人数×驻守数) 的互操作调用）。
        private static int _shelterLineFrame = -1;
        private static bool _shelterLineHasLeft, _shelterLineHasRight;
        private static float _shelterLineLeft, _shelterLineRight;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Enemy> _fleeEnemyBuffer;
        private static int _cachedKingdomId = -1;             // 用于检测换岛（Kingdom 实例变化）
        // 每帧缓存一次王国引用：ShouldFlee 强制补丁每帧对每个工人/弓箭手都会执行，
        // 补丁里各自去取 Managers.Inst / kingdom 是纯重复的互操作调用。
        private static Kingdom _frameKingdom;
        internal static Kingdom CachedKingdom => _frameKingdom;

        // 洞窟内交还原生：玩家进入洞窟/洞窟流程期间，MOD 不再干预任何 NPC 行为。
        // 洞窟战斗是游戏原生流程，MOD 的避怪/驻守/排队覆盖会与原生状态机冲突。
        private static bool _nativeBehaviorOnly;
        internal static bool NativeBehaviorOnly => _nativeBehaviorOnly;

        // ---- 增量 GC 错峰：把“每秒一次的整堆回收”摊成每帧一小片 ----
        // 游戏本体每帧产生约 76KB 托管垃圾（散在大量 Update/LateUpdate 的小分配里，无法逐条消除），
        // 235FPS 下约每秒触发一次整堆 GC，每次停顿 10~17ms（≈冻结 3~4 帧）——即“每秒卡一下”。
        // 这里改为手动驱动增量回收：每帧只推进 0.12ms 级的一小片，一次整堆回收摊到几十帧里，观感上不再有停顿。
        // 安全策略：先切 Manual，然后观察堆占用——若 10 秒内既没有出现回落迹象、或堆比启用时多出 128MB，
        // 说明该运行时的增量回收没有真正推进，立刻退回引擎默认模式（等价于从未启用）。
        private const ulong GcSliceNanoseconds = 250000;              // 每帧最多 0.25ms 的 GC 时间片（约 60ms/秒）
        private const long GcHeapExtraLimit = 256L * 1024 * 1024;     // 相对启用时堆占用的增长上限（超过即判定没在回收）
        private const float GcVerifySeconds = 10f;                    // 自校验宽限窗口（读档/加载期间堆本来会长）
        private static int _gcState;                                  // 0=未尝试 1=增量中 2=不用/已放弃
        private static long _gcBaseline;
        private static float _gcVerifyUntil;
        private static float _nextGcCheck;

        /// <summary>
        /// 记录补丁挂载失败：游戏更新导致个别目标方法改名/改签名时，只降级对应功能，不影响插件整体加载。
        /// </summary>
        internal static void NotePatchFailure(string patchName, Exception e)
        {
            ModPerf.Note("补丁 " + patchName + " 挂载失败（" + e.GetType().Name + "：" + e.Message + "），对应功能已降级");
        }

        /// <summary>插件启动时调用一次：把 GC 切换到“手动 + 增量”模式（不支持的运行时保持原样）。</summary>
        internal static void InitIncrementalGc()
        {
            if (_gcState != 0) return;
            _gcState = 2;
            try
            {
                // 运行时（il2cpp）自带增量回收能力（il2cpp_gc_collect_a_little / set_mode），
                // 这里直接切到手动模式，由 Update 每帧推进一小片；切不过去就保持默认行为。
                UnityEngine.Scripting.GarbageCollector.SetMode(UnityEngine.Scripting.GarbageCollector.Mode.Manual);
                if (UnityEngine.Scripting.GarbageCollector.GetMode() != UnityEngine.Scripting.GarbageCollector.Mode.Manual)
                {
                    ModPerf.Note("当前运行时无法切换到增量 GC（GCMode 仍为 " +
                        UnityEngine.Scripting.GarbageCollector.GetMode() + "），卡顿可能来自引擎整堆回收");
                    return;
                }
                _gcBaseline = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
                _gcVerifyUntil = Time.unscaledTime + GcVerifySeconds;
                _nextGcCheck = Time.unscaledTime + 2f;
                _gcState = 1;
            }
            catch (Exception e)
            {
                _gcState = 2;
                // 切到 Manual 后若后续步骤抛异常，必须恢复引擎默认回收，否则游戏会失去自动 GC
                try { UnityEngine.Scripting.GarbageCollector.SetMode(UnityEngine.Scripting.GarbageCollector.Mode.Enabled); }
                catch { }
                ModPerf.Note("增量 GC 不可用（" + e.GetType().Name + "：" + e.Message + "），保持引擎默认回收");
            }
        }

        /// <summary>每帧推进一小片增量回收。必须在所有提前返回之前调用（读档/加载期间也要推进）。</summary>
        private static void PumpIncrementalGc(float now)
        {
            if (_gcState != 1) return;
            try
            {
                UnityEngine.Scripting.GarbageCollector.CollectIncremental(GcSliceNanoseconds);
                if (now < _nextGcCheck) return;
                _nextGcCheck = now + 1f;
                // 看门狗：过了宽限期堆占用仍比启用时高出一大截，说明这一版运行时的增量回收没有真正推进，
                // 立刻退回引擎默认模式（等价于从未启用），避免堆无限膨胀。
                if (now < _gcVerifyUntil || _gcBaseline <= 0) return;
                long used = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
                if (used > _gcBaseline + GcHeapExtraLimit) StopIncrementalGc();
            }
            catch { StopIncrementalGc(); }
        }

        private static void StopIncrementalGc()
        {
            _gcState = 2;
            try { UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled; }
            catch { }
            ModPerf.Note("增量 GC 已停用（堆增长超过看门狗阈值或运行时异常），退回引擎默认回收");
        }
        /// <summary>当前是否有危险敌人（缓存表为空时，避怪补丁可整段跳过）。</summary>
        internal static bool HasDangerousEnemies => _fleeEnemyX.Count > 0;

        // 城墙边界缓存（供弓箭手守墙bug修正使用）
        private struct WallBound { public float X; public float HalfW; public bool UnderConstruction; }
        private static readonly List<WallBound> _wallBounds = new();
        // 城墙几何缓存：CollectWallBounds 重建时顺带算出该侧最外沿与主城分界，
        // 让 ShouldFlee 热路径的 ComputeFleeRange / HasCompletedWallOnSide / TryGetOuterWallX 都是 O(1)，
        // 不再对每个单位每帧重复读取主城坐标并遍历墙体列表。
        private static bool _wallGeoValid;
        private static bool _wallGeoHasCastle;
        private static float _wallGeoCastleX;
        private static bool _wallHasLeft, _wallHasRight;
        private static float _wallOuterLeft, _wallOuterRight;

        /// <summary>正在回城驻守的工人状态：驻守侧、驻守点 X（首次触发时算一次）、是否同时暂停了工作。</summary>
        private sealed class ShelterWorkerState
        {
            public Worker Worker;
            public Side Side;
            public float StationX;
            public bool UsedWall;        // 驻守点是否按已完成城墙计算（决定何时把移动交还原生）
            public bool WorkPaused;      // 手上工作已挪进 _queuedWork 并保留工作位归属
            public bool HandedOver;      // 移动已交还游戏原生（Flee/Shelter），MOD 不再接管
        }

        // 禁用排队机制：记录钳制前的原始排队值（键为对象实例ID），关闭开关时按原值立即还原
        private static readonly Dictionary<int, int> _savedGuardDepth = new();
        private static readonly Dictionary<int, int> _savedKnightRank = new();
        private bool _lastDisableWallQueue;
        private static float _nextWorkBalance;        // 下一次排队工作就近改派时刻
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker> _balanceWorkerBuffer;
        // 就近改派复用的“空闲候选”池：每轮只筛一次，避免对每个排队工作重复做互操作状态查询（O(n²)）
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker> _balanceIdleBuffer;
        private static float[] _balanceIdleX;
        // 传送门被毁后改派驻守侧时复用的工人缓冲
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker> _stationWorkerBuffer;
        private static float _nextStationSideCheck;   // 下一次传送门驻守侧检测时刻（周期检测）
        // 驻守侧改派事件状态：连续两次检测到同一侧缺门才执行，避免传送门销毁/切换瞬间的瞬态 null
        // 把整侧驻军错误改派；已处理后不再每 2 秒全量扫描工人（新工人由 OnEnable 补丁处理）。
        private static Side? _pendingMissingPortalSide;
        private static int _missingPortalStreak;
        private static Side? _handledMissingPortalSide;
        // 周期性遍历复用缓冲：修正流程每 2 秒执行一次，反复分配 IL2CPP 数组会造成 GC 尖峰与掉帧
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Archer> _archerBuffer;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Wall> _wallBuffer;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GuardSlot> _guardSlotBuffer;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Knight> _knightBuffer;
        // 攻门（付费冲锋）小队优先级：PayableBorder.Pay 遍历骑士时只放行选中的那支小队
        private static int _chargeBestId = -1;          // 选中小队的实例 ID（IL2CPP 实例 ID 常为负数）
        private static bool _chargeHasPick;             // 是否已选中可用小队（不能用 ID 正负判断）
        private static bool _chargePickActive;          // 处于 PayableBorder.Pay 执行期间
        private static bool _chargePicking;             // 正在计算最佳小队（绕过 CanCharge 过滤）

        // 全局重型刷新槽位：本组件与地图覆盖层的周期刷新共用，同一帧只允许一个重型任务执行，
        // 且相邻两个重型任务之间至少空出 HeavySlotGapFrames 帧，避免多个全场景扫描/遍历叠在连续帧上形成帧尖峰
        private static int _heavySlotFrame = -1000;

        // 摇铃立即上船的待处理队列：延后一帧再 Embark，避开读档恢复乘客时游戏自身紧接着的 Embark。
        // 同一单位连续两次 Embark 会各占一个座位（第二次占座不释放），下船时重复处理导致整船人卡死。
        internal static readonly List<Embarkee> _pendingInstantBoards = new List<Embarkee>();

        // ---- 摇铃选人窗口 ----
        // 玩家付钱摇铃时先弹出选人窗口，确认后再按所选人数放行游戏原生的登船分配。
        // 配额只作用于本次摇铃的那艘船：原生分配在给单位指派上船目标时会被拦截，
        // 超过所选数量的单位不指派目标，因此不会出现多带人的情况。
        private static Boat _bellSelectBoat;                 // 正在选人的船（窗口打开期间有效）
        internal static bool _bellSummonFromPay;             // 本次 OnBoatSummonBellRang 是否由摇铃付钱触发
        internal static bool _bellAllowNativeSummon;         // 确认/取消后放行一次原生摇铃
        internal static bool _bellQuotaActive;               // 配额是否生效（确认后到下次摇铃）
        private static Embarkable _bellQuotaEmbarkable;      // 配额作用的登船点（本次摇铃的船）
        private static int _bellQuotaWorkers = -1;           // 工人上限（-1 表示不限制）
        private static int _bellQuotaArchers = -1;           // 弓箭手上限（只统计非骑士随从）
        private static int _bellQuotaKnights = -1;           // 骑士小队上限
        private static readonly HashSet<int> _bellQuotaWorkerIds = new HashSet<int>();
        private static readonly HashSet<int> _bellQuotaArcherIds = new HashSet<int>();
        private static readonly HashSet<int> _bellQuotaKnightIds = new HashSet<int>();

        /// <summary>
        /// 申请本帧的重型刷新槽位。返回 false 表示本帧或上一帧已有其它重型任务在执行，
        /// 调用方不要重置自己的计时器，顺延到后续帧即可（各任务周期远大于一帧，不会饿死）。
        /// 帧间隔保证：两个重型任务之间至少空出 HeavySlotGapFrames 帧，把重活摊平到多帧。
        /// </summary>
        public static bool TryReserveHeavySlot()
        {
            int frame = Time.frameCount;
            if (frame - _heavySlotFrame <= HeavySlotGapFrames) return false;
            _heavySlotFrame = frame;
            return true;
        }

        private void Awake()
        {
            _lastDisableWallQueue = ModWindowBehaviour.DisableWallQueue;
            // 错峰初始化各周期任务：首帧若全部到期会连续多帧排队，这里按不同相位散开
            float now = Time.unscaledTime;
            _nextSafetyBoundsScan = now;
            _nextCacheRefresh = now + 0.1f;
            _nextWallQueueClamp = now + 0.6f;
            _nextHeavyWork = now + 0.7f;
            _nextWorkBalance = now + 0.9f;
        }

        private void Update()
        {
            // 刷新本帧王国引用（供热路径补丁复用，省掉每个单位每次的重复互操作）
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                _frameKingdom = managers != null ? managers.kingdom : null;
            }
            catch { _frameKingdom = null; }

            // 洞窟流程检测：进入洞窟后把 NPC 行为全部交还游戏原生，出洞窟后恢复 MOD 干预
            UpdateNativeBehaviorMode();

            // 增量 GC 时间片（放在所有提前返回之前：加载/菜单期间也要推进回收）
            PumpIncrementalGc(Time.unscaledTime);
            ModPerf.Tick(Time.unscaledDeltaTime * 1000f);

            if (!IsOverlayVisible())
            {
                // 读档/加载期间游戏会自己完成 Embark，本帧入队的请求已无意义，直接丢弃
                _pendingInstantBoards.Clear();
                // 读档/加载时游戏会自行恢复乘客，本次摇铃的配额不能再拦截这些原生指派
                _bellQuotaActive = false;
                _bellQuotaEmbarkable = null;
                ClearBellQuotaUnits();
                return;
            }
            ProcessPendingInstantBoards();
            _isMenuOpen = IsMenuOpen();
            if (!_nativeBehaviorOnly) SyncWallQueueSwitch();

            // 暂停工作避怪中的工人：逐帧把 Mover 目标钉在驻守点、速度保持奔跑。
            // 原生 Flee 在“已安全/接近目标”时会把速度改成 walkSpeed，而且状态机每次重入 Flee 还会重算落点；
            // 这里每帧纠正，既保证始终跑回、不会一跑一走，也阻止其在到达城墙内侧后又被原生目标带回墙外。
            if (!_nativeBehaviorOnly && !_isMenuOpen && _shelterWorkers.Count > 0)
            {
                long markShelter = ModPerf.Mark();
                UpdateShelterWorkers();
                ModPerf.End("驻守工人", markShelter);
            }

            float now = Time.unscaledTime;
            bool modBehavior = !_nativeBehaviorOnly;

            // 城墙边界刷新：建墙/破墙后 0.5 秒内反映到避怪阈值计算（ShouldFlee 强制补丁用）
            if (modBehavior && now >= _nextSafetyBoundsScan && TryReserveHeavySlot())
            {
                _nextSafetyBoundsScan = now + SafetyBoundsScanInterval;
                long mark = ModPerf.Mark();
                RefreshWallBounds();
                ModPerf.End("城墙边界", mark);
            }

            // 危险敌人扫描：Worker/Archer 自带的 Scanner 探测半径固定约 6，fleeRange 写再大也看不见远处的敌人；
            // 这里用 EnemyManager.AllEnemies 自行扫描缓存，ShouldFlee 补丁只查缓存做浮点比较（0.3 秒刷新一次）
            if (modBehavior && now >= _nextFleeEnemyScan && TryReserveHeavySlot())
            {
                _nextFleeEnemyScan = now + FleeEnemyScanInterval;
                long mark = ModPerf.Mark();
                RefreshFleeEnemies();
                ModPerf.End("避怪扫描", mark);
            }

            // 排队工作就近改派：原版把新工作交给先入队的空闲工人，这里改成离工作点最近的空闲工人
            if (modBehavior && now >= _nextWorkBalance && TryReserveHeavySlot())
            {
                _nextWorkBalance = now + WorkBalanceInterval;
                long mark = ModPerf.Mark();
                RebalanceQueuedWork();
                ModPerf.End("工作改派", mark);
            }

            if (now >= _nextCacheRefresh && TryReserveHeavySlot())
            {
                _nextCacheRefresh = now + CacheInterval;
                long mark = ModPerf.Mark();
                RefreshCaches();
                ModPerf.End("缓存刷新", mark);
            }

            // 禁用排队时的兜底复钳：游戏会在夜袭等时机经其它分配路径重新写入排队值；
            // 分配补丁（Archer/Knight 分派与 RankKnights）已经即时复钳，这里只低频兜底
            if (modBehavior && ModWindowBehaviour.DisableWallQueue && now >= _nextWallQueueClamp && TryReserveHeavySlot())
            {
                _nextWallQueueClamp = now + WallQueueClampInterval;
                long mark = ModPerf.Mark();
                ClampWallQueueing();
                ModPerf.End("守墙复钳", mark);
            }

            // 钱袋国库联动（每帧：溢出即时存入，长按取款需帧级按键追踪）
            long markPurse = ModPerf.Mark();
            UpdatePurseTreasuryLink(now);
            ModPerf.End("钱袋国库", markPurse);

            // 传送门被摧毁后（某侧已无传送门）把长期驻守在该侧的工人改派到另一侧，只改驻守侧。
            // 恢复为周期检测：每 2 秒检查一次，只有“恰好一侧没有传送门”时才会写工人，其余时刻几乎零开销
            if (modBehavior && now >= _nextStationSideCheck && TryReserveHeavySlot())
            {
                _nextStationSideCheck = now + StationSideCheckInterval;
                long mark = ModPerf.Mark();
                ReassignStationSideAfterPortalDestroyed();
                ModPerf.End("驻守侧改派", mark);
            }

            if (modBehavior && now >= _nextHeavyWork && TryReserveHeavySlot())
            {
                _nextHeavyWork = now + HeavyInterval;
                long mark = ModPerf.Mark();
                FixWallDefensePositions();
                ModPerf.End("守墙修正", mark);
            }
        }

        /// <summary>
        /// 检测洞窟流程并切换“仅原生行为”模式：
        /// 只用 CaveHelper.InCaveSequence（玩家确实在洞窟内 _isInCave，或洞窟退出收尾序列）。
        /// 注意不能用 CurrentlyBombingPortal：它在普通游戏中也会按玩家所在侧返回一个洞窟门，
        /// 会导致 MOD 行为/摇铃/禁用排队被永久误关闭。
        /// </summary>
        private void UpdateNativeBehaviorMode()
        {
            bool native = false;
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                CaveHelper helper = managers != null ? managers.caveHelper : null;
                if (helper != null) native = helper.InCaveSequence;
            }
            catch { native = false; }
            if (native == _nativeBehaviorOnly) return;
            _nativeBehaviorOnly = native;
            if (native) EnterNativeBehaviorMode();
            else ExitNativeBehaviorMode();
        }

        /// <summary>进入洞窟：清掉所有 MOD 行为状态，并把守墙排队一次性还原为游戏原生值。</summary>
        private void EnterNativeBehaviorMode()
        {
            ModPerf.Note("检测到洞窟流程：暂停 MOD 的 NPC 行为干预，交还游戏原生");
            _fleeEnemyX.Clear();
            _fleeSideCacheValid = false;
            _stickyFleeArchers.Clear();
            _shelterWorkers.Clear();
            _shelterRemoveBuffer.Clear();
            _shelterLineFrame = -1;
            _pendingInstantBoards.Clear();
            try
            {
                // 开关本应生效时先还原排队值；把 _lastDisableWallQueue 置回 false，
                // 出洞窟后 SyncWallQueueSwitch 会检测到开关仍开启并重新钳制。
                bool restoreQueue = _lastDisableWallQueue;
                _lastDisableWallQueue = false;
                if (restoreQueue)
                {
                    Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                    Kingdom kingdom = managers != null ? managers.kingdom : null;
                    if (kingdom != null) RestoreWallQueueing(kingdom);
                }
            }
            catch { }
        }

        /// <summary>出洞窟：让所有周期任务立即补跑一次，恢复正常 MOD 行为。</summary>
        private void ExitNativeBehaviorMode()
        {
            ModPerf.Note("洞窟流程结束：恢复 MOD 的 NPC 行为干预");
            _nextSafetyBoundsScan = 0f;
            _nextFleeEnemyScan = 0f;
            _nextWorkBalance = 0f;
            _nextHeavyWork = 0f;
            _nextStationSideCheck = 0f;
            _lastDisableWallQueue = false;   // 若功能开关仍开启，SyncWallQueueSwitch 会立即重新钳制
        }

        /// <summary>
        /// 处理“摇铃立即上船”的待登船单位：延后一帧，让读档恢复乘客时游戏自身的 Embark 先执行。
        /// 若单位已被游戏登船、目标已失效或已不是船，就跳过，避免重复 Embark 造成重复占座。
        /// </summary>
        private static void ProcessPendingInstantBoards()
        {
            if (_pendingInstantBoards.Count == 0) return;
            // 洞窟流程中所有 NPC 行为交还游戏原生：不执行 MOD 的立即上船
            if (_nativeBehaviorOnly)
            {
                _pendingInstantBoards.Clear();
                return;
            }
            if (!ModWindowBehaviour.BellInstantBoard)
            {
                _pendingInstantBoards.Clear();
                return;
            }
            for (int i = _pendingInstantBoards.Count - 1; i >= 0; i--)
            {
                Embarkee embarkee = _pendingInstantBoards[i];
                _pendingInstantBoards.RemoveAt(i);
                if (embarkee == null) continue;
                try
                {
                    if (embarkee.IsEmbarked) continue;
                    Embarkable target = embarkee.EmbarkableTarget;
                    if (target == null || target._owner == null || target._owner.TryCast<Boat>() == null) continue;
                    embarkee.Embark();
                }
                catch { }
            }
        }

        // ================= 摇铃选人 =================

        /// <summary>打开摇铃选人窗口：读取当前岛上三类职业的实际人数，交给设置窗口显示。</summary>
        internal static bool BeginBellSelection(Boat boat)
        {
            if (boat == null) return false;
            if (ModWindowBehaviour.IsOpen) return false;   // 设置窗口已打开时不再叠加窗口
            Kingdom kingdom = TryGetKingdom();
            if (kingdom == null) return false;

            int maxWorkers = 0, maxArchers = 0, maxKnights = 0;
            try { if (kingdom.Workers != null) maxWorkers = kingdom.Workers.Count; } catch { }
            try { maxArchers = CountFreeArchers(kingdom); } catch { }
            try { if (kingdom.Knights != null) maxKnights = kingdom.Knights.Count; } catch { }

            _bellSelectBoat = boat;
            _bellQuotaActive = false;
            ClearBellQuotaUnits();
            // 显示失败（原生 UI 尚未就绪等）时返回 false，调用方放行原生摇铃，避免吞掉付钱效果
            if (!ModWindowBehaviour.ShowSailorSelect(maxWorkers, maxArchers, maxKnights))
            {
                _bellSelectBoat = null;
                return false;
            }
            return true;
        }

        /// <summary>玩家在窗口点“确定”：按选择调整船的席位数量，再执行游戏原生摇铃分配。</summary>
        internal static void ConfirmBellSelection(int workers, int archers, int knights)
        {
            Boat boat = _bellSelectBoat;
            _bellSelectBoat = null;
            if (boat == null) return;

            bool slotsAdjusted = false;
            try
            {
                AdjustBellSlots(boat, workers, archers, knights);
                slotsAdjusted = true;
            }
            catch { }

            try
            {
                // 原生分配在 OnBoatSummonBellRang 内同步完成（ToggleAllBoardingPermissions → DistributeEmbarkeesOfType），
                // 配额只需覆盖这一次同步调用；调用结束立即清除，避免影响读档/返回旧岛时的原生指派。
                if (slotsAdjusted)
                {
                    _bellQuotaEmbarkable = boat._embarkable;
                    _bellQuotaWorkers = Mathf.Max(0, workers);
                    _bellQuotaArchers = Mathf.Max(0, archers);
                    _bellQuotaKnights = Mathf.Max(0, knights);
                    ClearBellQuotaUnits();
                    _bellQuotaActive = true;
                }
                InvokeNativeBellSummon(boat);
            }
            catch { }
            finally
            {
                _bellQuotaActive = false;
                _bellQuotaEmbarkable = null;
                ClearBellQuotaUnits();
            }
        }

        /// <summary>窗口被强制关闭（游戏离开游玩状态）时丢弃本次选择，不执行原生召唤。</summary>
        internal static void AbortBellSelection()
        {
            _bellSelectBoat = null;
            _bellQuotaActive = false;
            _bellQuotaEmbarkable = null;
            ClearBellQuotaUnits();
        }

        /// <summary>放行一次原生摇铃；放行标志避免被本模组自己的 Prefix 再次拦截。</summary>
        private static void InvokeNativeBellSummon(Boat boat)
        {
            if (boat == null) return;
            _bellAllowNativeSummon = true;
            try { boat.OnBoatSummonBellRang(); }
            catch { }
            finally { _bellAllowNativeSummon = false; }
        }

        /// <summary>
        /// 按选择调整船的登船席位：原生主船只有 3 工人、4 弓箭手、3 骑士小队。
        /// 超过原生容量时在席位列表尾部追加 EmbarkeeSlot；少于原生容量时移除尾部空闲席位。
        /// 骑士随从以 Stowaway（slotId=-1）方式随骑士上船，不占用弓箭手席位，因此无需为其预留。
        /// </summary>
        private static void AdjustBellSlots(Boat boat, int workers, int archers, int knights)
        {
            Embarkable embarkable = boat != null ? boat._embarkable : null;
            if (embarkable == null) return;
            EnsureSlotCapacity(embarkable, "Worker", Mathf.Max(0, workers));
            EnsureSlotCapacity(embarkable, "Archer", Mathf.Max(0, archers));
            EnsureSlotCapacity(embarkable, "Knight", Mathf.Max(0, knights));
        }

        /// <summary>把某职业的席位数量调整到 desired（尾部增删，已占用的席位不删除）。</summary>
        private static void EnsureSlotCapacity(Embarkable embarkable, string typeName, int desired)
        {
            if (embarkable == null || desired < 0) return;
            try
            {
                Il2CppSystem.Type key;
                Il2CppSystem.Collections.Generic.List<EmbarkeeSlot> slots;
                // 类型未注册席位时不做处理：主船在 OnEnable 中已为 Worker/Archer/Knight 注册原生席位，
                // 这里只调整已有列表，避免重复注册造成状态不一致。
                if (!TryFindSlotList(embarkable, typeName, out key, out slots)) return;
                if (slots == null) return;

                // 删除多余尾部席位：只删除空席位，避免把已经登船的单位孤立在船外
                while (slots.Count > desired)
                {
                    EmbarkeeSlot last = slots[slots.Count - 1];
                    if (last == null || last._occupant != null || last.IsOccupied) break;
                    slots.RemoveAt(slots.Count - 1);
                }
                // 追加额外席位（多出的人“另外申请席位”）
                for (int i = slots.Count; i < desired; i++)
                    slots.Add(new EmbarkeeSlot(embarkable, key, i));
            }
            catch { }
        }

        /// <summary>在船的席位字典里按职业名找到对应的席位列表。</summary>
        private static bool TryFindSlotList(Embarkable embarkable, string typeName,
            out Il2CppSystem.Type key, out Il2CppSystem.Collections.Generic.List<EmbarkeeSlot> slots)
        {
            key = null;
            slots = null;
            try
            {
                var dict = embarkable._slots;
                if (dict == null) return false;
                var keys = dict.Keys;
                if (keys == null) return false;
                int count = keys.Count;
                if (count <= 0) return false;
                var keyArray = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppSystem.Type>(count);
                keys.CopyTo(keyArray, 0);
                for (int i = 0; i < count; i++)
                {
                    Il2CppSystem.Type t = keyArray[i];
                    if (t == null) continue;
                    string name = null;
                    try { name = t.Name; } catch { }
                    if (name == typeName)
                    {
                        key = t;
                        slots = dict[t];
                        return slots != null;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>当前岛上不属于骑士小队的自由弓箭手数量（骑士随从由骑士上船时自动携带）。</summary>
        private static int CountFreeArchers(Kingdom kingdom)
        {
            int count = 0;
            try
            {
                var archers = kingdom.Archers;
                if (archers == null) return 0;
                int total = archers.Count;
                var buffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Archer>(total);
                archers.CopyTo(buffer, 0);
                for (int i = 0; i < total; i++)
                {
                    Archer archer = buffer[i];
                    if (archer == null) continue;
                    try { if (archer.isKnightSoldier) continue; } catch { }
                    count++;
                }
            }
            catch { }
            return count;
        }

        private static Kingdom TryGetKingdom()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                return managers != null ? managers.kingdom : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 登船配额过滤：只放行所选数量以内的工人/自由弓箭手/骑士。
        /// 骑士随从弓箭手（isKnightSoldier）随骑士行动，不占“弓箭手”名额。
        /// 返回 false 时游戏不会给该单位指派上船目标，单位留在岸上。
        /// </summary>
        internal static bool AcceptBellUnit(int kind, Embarkee embarkee)
        {
            if (embarkee == null) return true;
            int id;
            HashSet<int> taken;
            int limit;
            switch (kind)
            {
                case 0: taken = _bellQuotaWorkerIds; limit = _bellQuotaWorkers; break;
                case 1: taken = _bellQuotaArcherIds; limit = _bellQuotaArchers; break;
                case 2: taken = _bellQuotaKnightIds; limit = _bellQuotaKnights; break;
                default: return true;
            }
            if (limit < 0) return true;
            try { id = embarkee.GetInstanceID(); } catch { return true; }
            if (taken.Contains(id)) return true;          // 同一单位重复指派不重复占名额
            if (taken.Count >= limit) return false;
            taken.Add(id);
            return true;
        }

        private static void ClearBellQuotaUnits()
        {
            _bellQuotaWorkerIds.Clear();
            _bellQuotaArcherIds.Clear();
            _bellQuotaKnightIds.Clear();
        }

        /// <summary>
        /// 配额判定入口（Harmony Prefix 调用）：只在本次摇铃的那艘船上生效。
        /// 骑士随从弓箭手随骑士上船，不占“弓箭手”名额。
        /// </summary>
        internal static bool BellQuotaAllows(Embarkee embarkee, Embarkable embarkable)
        {
            if (!_bellQuotaActive) return true;
            if (embarkee == null || embarkable == null) return true;
            if (embarkable != _bellQuotaEmbarkable) return true;
            try
            {
                string typeName = null;
                try { typeName = embarkee.UnitType != null ? embarkee.UnitType.Name : null; } catch { }
                if (typeName == "Worker") return AcceptBellUnit(0, embarkee);
                if (typeName == "Knight") return AcceptBellUnit(2, embarkee);
                if (typeName == "Archer")
                {
                    Archer archer = embarkee.GetComponent<Archer>();
                    bool knightSoldier = false;
                    try { knightSoldier = archer != null && archer.isKnightSoldier; } catch { }
                    if (knightSoldier) return true;   // 骑士随从由骑士携带，不占自由弓箭手名额
                    return AcceptBellUnit(1, embarkee);
                }
                return true;
            }
            catch { return true; }
        }

        /// <summary>
        /// 检测换岛（Kingdom 实例变化）：旧岛的墙体缓存、已取消工作全部作废，
        /// 避免拿旧岛数据判断新岛。
        /// </summary>
        private void TrackKingdomChange(Kingdom kingdom)
        {
            try
            {
                int kid = kingdom.GetInstanceID();
                if (kid == _cachedKingdomId) return;
                _cachedKingdomId = kid;
                _wallBounds.Clear();
                _wallGeoValid = false;
                _fleeSideCacheValid = false;
                _shelterLineFrame = -1;
                _pendingMissingPortalSide = null;
                _missingPortalStreak = 0;
                _handledMissingPortalSide = null;
                _nextWallBoundsScan = 0f;        // 新岛必须立刻重建墙体边界
                _nextSafetyBoundsScan = 0f;
                _nextFleeEnemyScan = 0f;
                _fleeEnemyX.Clear();
                _stickyFleeArchers.Clear();      // 旧岛弓箭手的避怪粘滞标记作废（对象已销毁）
                _shelterWorkers.Clear();          // 旧岛工人的驻守状态作废（对象已销毁）
                _towerGuardSlotCache.Clear();     // 旧岛守卫槽缓存作废（对象已销毁）
                _pendingInstantBoards.Clear();
                _bellQuotaActive = false;
                _bellQuotaEmbarkable = null;
                ClearBellQuotaUnits();
                float now = Time.unscaledTime;
                _nextHeavyWork = now + 0.7f;     // 换岛后错峰，避免与其它重型任务同帧执行
                _nextStationSideCheck = 0f;      // 换岛/读档后立即做一次驻守侧改派，避免工人先跑向旧驻守侧
            }
            catch { }
        }

        private void RefreshCaches()
        {
            _cachedPlayer = null;
            _cachedPlayer2 = null;
            _cachedCastle = null;
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                if (managers == null) return;
                Kingdom kingdom = managers.kingdom;
                if (kingdom == null) return;

                Player player = kingdom.playerOne ?? kingdom.GetPlayer(0);
                _cachedPlayer = player;
                // 分屏玩家2（单人游戏 GetPlayer(1) 返回空或玩家1本身，后者需剔除）
                try
                {
                    _cachedPlayer2 = kingdom.GetPlayer(1);
                    if (_cachedPlayer2 != null && player != null && _cachedPlayer2.playerId == player.playerId)
                        _cachedPlayer2 = null;
                }
                catch { _cachedPlayer2 = null; }

                _cachedCastle = kingdom.castle;
                TrackKingdomChange(kingdom);

                // 玩家最高移速提升（功能开关）：开启时抬速并记录原始值，关闭时还原
                SyncPlayerSpeedBoost(player, _cachedPlayer2);
            }
            catch { }

            // 银行家（税官）缓存：FindObjectsByType(含隐藏对象) 是全场景遍历，
            // 由 ResolveBanker 分享给地图覆盖层并做 2 秒限频，避免两边各每 0.25s 扫一次场景
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                _cachedBanker = ResolveBanker(kingdom);
            }
            catch { _cachedBanker = null; }
        }

        /// <summary>
        /// 解析银行家（税官）：优先 kingdom.banker，其次场景查找（含隐藏对象）兜底。
        /// 场景查找是全场景遍历，这里共用一份缓存并限频（BankerScanInterval），
        /// 本组件与地图覆盖层都通过它取税官，避免两边各每 0.25s 扫描一次造成周期性卡顿。
        /// </summary>
        internal static Banker ResolveBanker(Kingdom kingdom)
        {
            int kingdomId = -1;
            try { if (kingdom != null) kingdomId = kingdom.GetInstanceID(); } catch { }
            if (kingdomId != _sharedBankerKingdomId)
            {
                // 换岛：旧岛的税官引用作废，立刻允许下一次场景查找
                _sharedBankerKingdomId = kingdomId;
                _sharedBanker = null;
                _nextBankerScan = 0f;
            }

            // 缓存对象已被销毁时丢弃（不占用限频窗口，下一次调用可立即重找）
            if (_sharedBanker != null)
            {
                try { if (_sharedBanker.gameObject != null) return _sharedBanker; } catch { }
                _sharedBanker = null;
            }
            if (kingdom == null) return null;

            try { _sharedBanker = kingdom.banker; } catch { _sharedBanker = null; }
            if (_sharedBanker != null)
            {
                try { if (_sharedBanker.gameObject != null) return _sharedBanker; } catch { }
                _sharedBanker = null;
            }

            float now = Time.unscaledTime;
            if (now < _nextBankerScan) return null;
            _nextBankerScan = now + BankerScanInterval;
            try
            {
                var bankers = UnityEngine.Object.FindObjectsByType<Banker>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (bankers.Length > 0) _sharedBanker = bankers[0];
            }
            catch { }
            return _sharedBanker;
        }

        /// <summary>
        /// 把税官每日利息上限改写为 MOD 设定值（原版预制体 maxInterest=8）。
        /// 每日结算公式为 min(maxInterest, round(国库 × dailyInterest)) 并加回国库，
        /// 因此只需改 maxInterest，不必干预 Banker.HandleOnDayStart 的结算逻辑。
        /// </summary>
        internal static void ApplyDailyInterestCap(Banker banker)
        {
            if (banker == null) return;
            try
            {
                if (banker.maxInterest != DailyInterestCap) banker.maxInterest = DailyInterestCap;
            }
            catch { }
        }

        // 开启移速提升前各坐骑的原始奔跑速度（关闭开关时按原值还原）
        private struct BoostedSteed { public int Id; public Steed Steed; public float BaseRunSpeed; public float BoostedRunSpeed; }
        private static readonly List<BoostedSteed> _boostedSteeds = new List<BoostedSteed>();

        /// <summary>
        /// 按“玩家移动速度提升”开关同步移速：开启时把当前坐骑的奔跑速度提升到原值的 150%（+50%），
        /// 关闭时把之前改过的坐骑全部还原，保证开关即时生效。
        /// </summary>
        private static void SyncPlayerSpeedBoost(Player p1, Player p2)
        {
            if (ModWindowBehaviour.BoostPlayerSpeed)
            {
                BoostPlayerRunSpeed(p1);
                BoostPlayerRunSpeed(p2);
                return;
            }
            if (_boostedSteeds.Count == 0) return;

            // 正在奔跑的目标速度也退回原值（只认我们写入的精确值，避免误伤冲刺等更高速度）
            RestorePlayerMoverSpeed(p1);
            RestorePlayerMoverSpeed(p2);
            for (int i = 0; i < _boostedSteeds.Count; i++)
            {
                try
                {
                    Steed s = _boostedSteeds[i].Steed;
                    if (s == null) continue;
                    float cur = s.runSpeed;
                    // 只还原落在 [原值, 提升值] 之间的数值，避免覆盖其他来源的更高特殊速度
                    if (cur >= _boostedSteeds[i].BaseRunSpeed - 0.05f && cur <= _boostedSteeds[i].BoostedRunSpeed + 0.05f)
                        s.runSpeed = _boostedSteeds[i].BaseRunSpeed;
                }
                catch { }
            }
            _boostedSteeds.Clear();
        }

        /// <summary>
        /// 把玩家的奔跑速度提升到当前坐骑基础值的 150%：
        /// 直接改坐骑的 runSpeed，让游戏下一次进入奔跑时按新速度走；
        /// 同时把当前已生效的移动目标速度抬到提升值，避免正在奔跑的这一段仍停留在旧速度。
        /// 只处理“不低于该坐骑原奔跑速度”的移动——行走速度远低于原值，冲刺等更高特殊速度也一律不动。
        /// </summary>
        private static void BoostPlayerRunSpeed(Player player)
        {
            if (player == null) return;
            float baseSpeed = 0f, target = 0f;
            bool boosted = false;
            try
            {
                Steed steed = player.steed;
                if (steed != null)
                {
                    baseSpeed = GetSteedBaseRunSpeed(steed, steed.runSpeed);
                    target = baseSpeed * PlayerRunSpeedBoostRatio;
                    // 已是更高特殊速度时不改写，避免覆盖游戏自身的加速效果
                    if (target > baseSpeed + 0.01f && steed.runSpeed <= target + 0.05f)
                    {
                        RememberSteedBaseSpeed(steed, baseSpeed, target);
                        if (Math.Abs(steed.runSpeed - target) > 0.01f) steed.runSpeed = target;
                        boosted = true;
                    }
                }
            }
            catch { }
            if (!boosted) return;
            try
            {
                Mover mover = player.mover;
                // 只在真正按住奔跑键（Run 态）时改当前速度：松开 Shift 后玩家进入 Glide(9) 滑行态，
                // 原生 isRunning 在该态仍为 true（速度 > glidePayThreshold 才算奔跑），若继续抬速会导致
                // 速度永远高于阈值、卡死在奔跑。Glide 期间不抬速，让速度自然衰减恢复行走。
                if (mover != null && player.actionState == Player.ActionState.Run)
                {
                    float speed = mover._moveSpeed;
                    // 仅把“还停在原奔跑速度”的那一段抬到提升值；已经是提升值则不重复写，
                    // 松开冲刺键后游戏把速度切回行走值时也绝不把它改回奔跑速度
                    if (Math.Abs(speed - baseSpeed) <= 0.05f)
                        mover._moveSpeed = target;
                }
            }
            catch { }
        }

        /// <summary>取坐骑被提升前的原始奔跑速度（未记录过则视为当前值）。</summary>
        private static float GetSteedBaseRunSpeed(Steed steed, float current)
        {
            try
            {
                int id = steed.GetInstanceID();
                for (int i = 0; i < _boostedSteeds.Count; i++)
                    if (_boostedSteeds[i].Id == id) return _boostedSteeds[i].BaseRunSpeed;
            }
            catch { }
            return current;
        }

        /// <summary>记录坐骑被改动前的原始奔跑速度与提升后的目标值（同一坐骑只记录一次）。</summary>
        private static void RememberSteedBaseSpeed(Steed steed, float baseSpeed, float boostedSpeed)
        {
            try
            {
                int id = steed.GetInstanceID();
                for (int i = 0; i < _boostedSteeds.Count; i++)
                {
                    if (_boostedSteeds[i].Id != id) continue;
                    BoostedSteed rec = _boostedSteeds[i];
                    rec.BoostedRunSpeed = boostedSpeed;
                    _boostedSteeds[i] = rec;
                    return;
                }
                if (_boostedSteeds.Count >= 8) return;   // 正常只会接触几匹马，上限防止列表无限增长
                _boostedSteeds.Add(new BoostedSteed { Id = id, Steed = steed, BaseRunSpeed = baseSpeed, BoostedRunSpeed = boostedSpeed });
            }
            catch { }
        }

        /// <summary>关闭开关时把玩家当前奔跑目标速度退回该坐骑的原始值。</summary>
        private static void RestorePlayerMoverSpeed(Player player)
        {
            if (player == null) return;
            try
            {
                Steed steed = player.steed;
                Mover mover = player.mover;
                if (steed == null || mover == null) return;
                int id = steed.GetInstanceID();
                for (int i = 0; i < _boostedSteeds.Count; i++)
                {
                    if (_boostedSteeds[i].Id != id) continue;
                    BoostedSteed rec = _boostedSteeds[i];
                    if (Math.Abs(mover._moveSpeed - rec.BoostedRunSpeed) <= 0.05f)
                        mover._moveSpeed = rec.BaseRunSpeed;
                    return;
                }
            }
            catch { }
        }

        /// <summary>钱袋国库联动（每帧调用）：有效金币上限随钻石数下降，超出部分自动存入国库；空袋长按支付键取款填满。</summary>
        private void UpdatePurseTreasuryLink(float now)
        {
            if (!ModWindowBehaviour.LinkPurseTreasury) return;
            Castle castle = _cachedCastle;
            if (castle == null) return;   // 尚无城堡时不做任何转移
            // 国库未解锁（还没有银行家）时没有真实账本：
            // Castle._currentCoinCount 只是城堡金币堆的显示镜像（由 SendStashCount RPC 同步），不参与存档，
            // 写进去金币会从钱袋消失却不落账，读出来还会凭空造币。因此没有银行家时整个联动不生效
            Banker banker = _cachedBanker;
            if (banker == null) return;
            HandlePurseLink(_cachedPlayer, 0, castle, banker, now, ref _payHoldStartP1);
            HandlePurseLink(_cachedPlayer2, 1, castle, banker, now, ref _payHoldStartP2);
        }

        /// <summary>读国库账本：优先税官账本（Banker._stashedCoins），无税官时回退城堡显示字段。</summary>
        internal static int ReadTreasury(Banker banker, Castle castle)
        {
            if (banker != null) { try { return banker._stashedCoins; } catch { } }
            try { return castle._currentCoinCount; } catch { return 0; }
        }

        /// <summary>
        /// 写国库账本：税官账本 + 城堡金币堆显示同步刷新。
        /// 必须调用 Castle.SetStash 立即重绘金币堆——只写字段/CallSendStashCount 时，
        /// 画面要等游戏自己花钱或税官下次存钱才更新，表现为“国库显示不随取款/存款变化”。
        /// </summary>
        private static void WriteTreasury(Banker banker, Castle castle, int value)
        {
            if (banker != null) { try { banker._stashedCoins = value; } catch { } }
            try { castle._currentCoinCount = value; } catch { }
            try { castle.SetStash(value); } catch { }
            try { castle.SendStashCount(); } catch { }
        }

        /// <summary>单个玩家的钱袋联动：先处理溢出存入，再处理空袋长按取款。</summary>
        private void HandlePurseLink(Player p, int playerIndex, Castle castle, Banker banker, float now, ref float holdStart)
        {
            if (p == null) { holdStart = -1f; return; }
            int coins, gems;
            Wallet wallet;
            try { coins = p.coins; gems = p.gems; wallet = p.wallet; } catch { holdStart = -1f; return; }
            // 钻石占钱袋容量（1 颗钻石 = 3 金币位），有效金币上限 = 38 - 3×钻石数，下限 0
            int maxCoins = Math.Max(0, PurseMaxCoins - 3 * gems);

            // 溢出存入：钱袋金币超过有效上限时把多余部分装入国库
            if (coins > maxCoins)
            {
                int excess = coins - maxCoins;
                try
                {
                    int stash = ReadTreasury(banker, castle);
                    wallet.RemoveCurrency(CurrencyType.Coins, excess);
                    WriteTreasury(banker, castle, stash + excess);
                    coins = maxCoins;
                }
                catch { }
            }

            // 空袋取款：菜单/MOD 窗口打开时游戏输入被屏蔽，不判定按键。
            // 只在松开按键时重置计时：按住支付键移动时钱袋会被陆续花空，
            // 若“袋里有币”也重置计时，空袋后还要重新等阈值，表现为移动中支付不跟手。
            // 防误触语义保留：刚按下时仍要按住超过阈值，短点击不会取款。
            bool held = !_isMenuOpen && !ModWindowBehaviour.IsOpen && SafePayHeld(playerIndex);
            if (!held) { holdStart = -1f; return; }                 // 松键/输入屏蔽后重置，下次取款需重新长按
            if (holdStart < 0f) holdStart = now;                    // 按下即开始计时（袋里有币也累计，空袋瞬间即可取款）
            if (coins > 0) return;                                  // 袋里有币：保留已累计的长按时间
            if (now - holdStart < PayHoldThreshold) return;         // 未达阈值（短点击不触发）
            // 触发后不清零：持续按住时，后续每次花空钱袋都能立即补款（移动中跟手）
            try
            {
                int stash = ReadTreasury(banker, castle);
                if (stash <= 0) return;
                // 取出量 = 填满有效上限所需金币数（受钻石占容量影响），国库不足则全取
                int take = Math.Min(maxCoins, stash);
                if (take <= 0) return;
                WriteTreasury(banker, castle, stash - take);
                wallet.AddCurrency(CurrencyType.Coins, take);
            }
            catch { }
        }

        /// <summary>安全读取指定玩家的支付键按住状态（互操作/配置异常时视为未按）。</summary>
        private static bool SafePayHeld(int playerIndex)
        {
            try { return HotkeyBindings.IsPayKeyHeld(playerIndex); } catch { return false; }
        }

        // ==================== 墙体内部守墙修正 ====================

        /// <summary>
        /// 游戏原生bug修正入口：弓箭手守墙待机位有时会位于墙体内部。纠错类任务按 HeavyInterval 低频执行。
        /// 禁用排队的复钳由分配补丁即时触发、另有 WallQueueClampInterval 兜底，这里不再重复执行。
        /// </summary>
        private void FixWallDefensePositions()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return;

                // 墙体只在建造/被毁时变化，边界缓存按 WallBoundsScanInterval 重建即可
                float now = Time.unscaledTime;
                if (_wallBounds.Count == 0 || now >= _nextWallBoundsScan)
                {
                    CollectWallBounds(kingdom);
                    _nextWallBoundsScan = now + WallBoundsScanInterval;
                }
                if (_wallBounds.Count == 0) return;
                // 需要城堡位置判断"墙后"是哪一侧
                if (!TryGetX(kingdom.castle, out float castleX)) return;

                FixGuardSlotsInsideWalls(kingdom, castleX);
                FixArchersInsideWalls(kingdom, castleX);
            }
            catch { }
        }

        // ==================== 守墙排队禁用 ====================

        /// <summary>开关翻转检测：开启时立即钳制排队站位，关闭时立即还原游戏原生排队。</summary>
        private void SyncWallQueueSwitch()
        {
            bool disable = ModWindowBehaviour.DisableWallQueue;
            if (disable == _lastDisableWallQueue) return;
            _lastDisableWallQueue = disable;
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return;
                if (disable) DisableWallQueueing(kingdom);
                else RestoreWallQueueing(kingdom);
            }
            catch { }
        }

        /// <summary>取当前王国并复钳排队值（棋盘尚未创建时跳过）。</summary>
        private static void ClampWallQueueing()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom != null) DisableWallQueueing(kingdom);
            }
            catch { }
        }

        /// <summary>
        /// 禁用游戏自带的守墙排队机制：
        /// 1) 弓箭手：Kingdom.DistributeFreeArchers 按顺序给同侧弓箭手分配递增的 _guardDepth，
        ///    Archer.GetWallTargetPos 按"墙位 ∓（最小间距 + 深度×单位间距 + 随机偏移）"计算站位，
        ///    深度越大离墙越远；深度归零后统一站到墙后最近的可用距离（射程内）。
        /// 2) 骑士小队：Kingdom.RankKnights 给同侧骑士依次写入 rank = 1..N，
        ///    Knight.GetTargetPos 按"墙位 ∓ rank×_distanceFromWall"计算站位，
        ///    rank 归 1 后所有骑士（及其跟随的士兵）都站在墙后最近的一排。
        /// </summary>
        internal static void DisableWallQueueing(Kingdom kingdom)
        {
            // 洞窟流程期间不修改守墙排队，全部交还游戏原生
            if (_nativeBehaviorOnly) return;
            if (!ModWindowBehaviour.DisableWallQueue) return;
            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Archer> archers = kingdom.Archers;
                if (archers != null)
                {
                    int count = archers.Count;
                    if (count > 0)
                    {
                        if (_archerBuffer == null || _archerBuffer.Length < count)
                            _archerBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Archer>(Math.Max(count, 64));
                        var arr = _archerBuffer;
                        archers.CopyTo(arr, 0);
                        for (int i = 0; i < count; i++)
                        {
                            Archer a = arr[i];
                            if (a == null) continue;
                            try
                            {
                                // 只处理已分配守墙侧的弓箭手（未分配时 Side 为 0）
                                Side guardSide = a._guardSide;
                                if (guardSide != Side.Left && guardSide != Side.Right) continue;
                                int depth = a._guardDepth;
                                if (depth != 0)
                                {
                                    // 记录钳制前的真实排队深度（重新分配时覆盖为最新值），关闭开关后按此还原。
                                    // 阵亡单位不会回收条目，这里设上限，避免超长存档里字典无限增长（还原属尽力而为）
                                    if (_savedGuardDepth.Count > 2048) _savedGuardDepth.Clear();
                                    _savedGuardDepth[a.GetInstanceID()] = depth;
                                    a._guardDepth = 0;
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Knight> knights = kingdom.Knights;
                if (knights == null) return;
                int count = knights.Count;
                if (count <= 0) return;
                if (_knightBuffer == null || _knightBuffer.Length < count)
                    _knightBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Knight>(Math.Max(count, 16));
                var arr = _knightBuffer;
                knights.CopyTo(arr, 0);
                for (int i = 0; i < count; i++)
                {
                    Knight k = arr[i];
                    if (k == null) continue;
                    try
                    {
                        // 正在去拿取铁剑（盔甲）的路上不要动 rank：目标站位由 rank 推导，
                        // 中途改 rank 会让状态机把它判成“该回城墙”，打断拿取动作
                        if (k._targetArmor != null) continue;
                        // rank 从 1 起算，1 = 墙后最近的一排；归 1 即取消骑士序列
                        int rank = k.rank;
                        if (rank > 1)
                        {
                            if (_savedKnightRank.Count > 512) _savedKnightRank.Clear();
                            _savedKnightRank[k.GetInstanceID()] = rank;
                            k.rank = 1;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// 关闭“禁用排队机制”后立即恢复游戏原生排队：
        /// 把钳制前记录的原始 _guardDepth / rank 写回，弓箭手与骑士的目标位置由这两个值推导，
        /// 写回后它们会自行走回排队站位（无需重新触发游戏的分配流程）。
        /// </summary>
        internal static void RestoreWallQueueing(Kingdom kingdom)
        {
            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Archer> archers = kingdom.Archers;
                if (archers != null)
                {
                    int count = archers.Count;
                    if (count > 0)
                    {
                        if (_archerBuffer == null || _archerBuffer.Length < count)
                            _archerBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Archer>(Math.Max(count, 64));
                        var arr = _archerBuffer;
                        archers.CopyTo(arr, 0);
                        for (int i = 0; i < count; i++)
                        {
                            Archer a = arr[i];
                            if (a == null) continue;
                            try
                            {
                                if (_savedGuardDepth.TryGetValue(a.GetInstanceID(), out int depth) && depth > 0)
                                    a._guardDepth = depth;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            _savedGuardDepth.Clear();

            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Knight> knights = kingdom.Knights;
                if (knights != null)
                {
                    int count = knights.Count;
                    if (count > 0)
                    {
                        if (_knightBuffer == null || _knightBuffer.Length < count)
                            _knightBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Knight>(Math.Max(count, 16));
                        var arr = _knightBuffer;
                        knights.CopyTo(arr, 0);
                        for (int i = 0; i < count; i++)
                        {
                            Knight k = arr[i];
                            if (k == null) continue;
                            try
                            {
                                if (_savedKnightRank.TryGetValue(k.GetInstanceID(), out int rank) && rank > 1)
                                    k.rank = rank;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            _savedKnightRank.Clear();
        }

        /// <summary>收集真实墙体的水平边界（中心X与半宽），供弓箭手守墙bug修正使用。</summary>
        private void CollectWallBounds(Kingdom kingdom)
        {
            _wallBounds.Clear();
            _wallGeoValid = false;
            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Wall> walls = kingdom.Walls;
                int count = walls != null ? walls.Count : 0;
                if (count > 0)
                {
                    if (_wallBuffer == null || _wallBuffer.Length < count)
                        _wallBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Wall>(Math.Max(count, 16));
                    var arr = _wallBuffer;
                    walls.CopyTo(arr, 0);
                    for (int i = 0; i < count; i++)
                    {
                        Wall wall = arr[i];
                        if (!TryGetX(wall, out float x)) continue;
                        // 施工中的城墙不能算作安全边界：刚付款的新墙/新塔会把最外层边界推到怪堆里，
                        // 让驻守的工人被判定成“墙内/安全”而跑出去干活
                        bool underConstruction = false;
                        try
                        {
                            WorkableBuilding building = wall._workableBuilding;
                            underConstruction = building != null && building.UnderConstruction;
                        }
                        catch { }

                        // 墙体半宽：优先取碰撞体世界边界，失败用经验值 1（在建城墙通常还没有碰撞体，会走经验值）。
                        // 注：这里每次重读而不用实例缓存——城墙升级可能替换子物体上的碰撞体，
                        // 而半宽参与守墙/避怪判定（游戏性关键路径），缓存不准的代价远大于这点开销。
                        float halfW = 1f;
                        try
                        {
                            Collider2D col = wall.GetComponentInChildren<Collider2D>();
                            if (col != null) halfW = Math.Max(0.3f, col.bounds.extents.x);
                        }
                        catch { }
                        _wallBounds.Add(new WallBound { X = x, HalfW = halfW, UnderConstruction = underConstruction });
                    }
                }
            }
            catch { }
            // 即使本岛还没有墙，也要缓存主城位置：ComputeFleeRange 在无墙时按主城距离兜底
            RebuildWallGeoCache(kingdom);
        }

        /// <summary>
        /// 由 _wallBounds 一次性算出左右侧最外沿、是否有已完成城墙与主城分界（O(墙数)，每 0.5 秒一次）。
        /// 之后 ShouldFlee 热路径只读这些缓存字段，不再每个单位每帧重复读主城坐标并遍历墙列表。
        /// </summary>
        private static void RebuildWallGeoCache(Kingdom kingdom)
        {
            bool hasCastle = TryGetX(kingdom != null ? kingdom.castle : null, out float castleX);
            bool hasLeft = false, hasRight = false;
            float leftEdge = float.MaxValue, rightEdge = float.MinValue;
            for (int i = 0; i < _wallBounds.Count; i++)
            {
                WallBound b = _wallBounds[i];
                if (b.UnderConstruction) continue;
                float edgeLeft = b.X - b.HalfW;
                float edgeRight = b.X + b.HalfW;
                if (hasCastle)
                {
                    // 与旧逻辑一致：墙 X 恰好等于主城时，左右两侧都算
                    if (b.X <= castleX)
                    {
                        hasLeft = true;
                        if (edgeLeft < leftEdge) leftEdge = edgeLeft;
                    }
                    if (b.X >= castleX)
                    {
                        hasRight = true;
                        if (edgeRight > rightEdge) rightEdge = edgeRight;
                    }
                }
                else
                {
                    if (edgeLeft < leftEdge) leftEdge = edgeLeft;
                    if (edgeRight > rightEdge) rightEdge = edgeRight;
                }
            }

            _wallGeoHasCastle = hasCastle;
            _wallGeoCastleX = castleX;
            _wallOuterLeft = leftEdge;
            _wallOuterRight = rightEdge;
            if (hasCastle)
            {
                _wallHasLeft = hasLeft;
                _wallHasRight = hasRight;
            }
            else
            {
                // 取不到主城时旧逻辑把“任意已完成城墙”视为两侧都有墙，左右分别取全局最外沿
                bool any = leftEdge != float.MaxValue || rightEdge != float.MinValue;
                _wallHasLeft = any;
                _wallHasRight = any;
            }
            _wallGeoValid = true;
        }

        /// <summary>若 worldX 位于某墙体内部，计算修正位置（墙后城堡一侧，与墙保持 1 格间距）。</summary>
        private bool TryFixInsideWall(float worldX, float castleX, out float newX, out float wallX)
        {
            for (int i = 0; i < _wallBounds.Count; i++)
            {
                WallBound wb = _wallBounds[i];
                if (Math.Abs(worldX - wb.X) < wb.HalfW + 0.2f)
                {
                    wallX = wb.X;
                    float dir = castleX >= wb.X ? 1f : -1f;
                    newX = wb.X + dir * (wb.HalfW + 1f);
                    return true;
                }
            }
            newX = 0f;
            wallX = 0f;
            return false;
        }

        /// <summary>修正位于墙体内部的守卫槽（GuardSlot），弓箭手会自行走到修正后的位置。</summary>
        private void FixGuardSlotsInsideWalls(Kingdom kingdom, float castleX)
        {
            try
            {
                Il2CppSystem.Collections.Generic.HashSet<GuardSlot> slots = kingdom._guardSlots;
                if (slots == null || slots.Count <= 0) return;
                int slotCount = slots.Count;
                if (_guardSlotBuffer == null || _guardSlotBuffer.Length < slotCount)
                    _guardSlotBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GuardSlot>(Math.Max(slotCount, 16));
                var slotArr = _guardSlotBuffer;
                slots.CopyTo(slotArr, 0);
                for (int i = 0; i < slotCount; i++)
                {
                    GuardSlot slot = slotArr[i];
                    if (slot == null) continue;
                    Vector3 pos;
                    try { pos = slot.transform.position; } catch { continue; }

                    if (TryFixInsideWall(pos.x, castleX, out float newX, out float wallX))
                    {
                        try
                        {
                            slot.transform.position = new Vector3(newX, pos.y, pos.z);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 单个单位此刻的避怪阈值：墙外 = 到该侧城墙外沿的距离 ×1.2，墙内 = 0；
        /// 该侧没有已完成城墙（未建/全被摧毁）时改按到主城的距离 ×1.2 计算，连主城都取不到才兜底回退游戏原生距离 InitialFleeRange(6)。
        /// 注意：本值只作为 ShouldFlee 强制补丁的“触发阈值”使用，不再写回 Worker/Archer.fleeRange 字段——
        /// 游戏在 Worker.Behaviour 里还用 fleeRange 计算驻守/避怪落点（border - Random.Range(fleeRange, fleeRange+3) × 侧向，
        /// 原版 6 意味着站在城墙内侧 6~9 格），把动态值（墙内=0、贴墙=很小）写进去会让落点贴到城墙上。
        /// </summary>
        internal static float ComputeFleeRange(Kingdom kingdom, float x)
            => ComputeFleeRange(kingdom, x, AttackSideFromX(kingdom, x));

        /// <summary>同上，但侧别由调用方给（补丁里本来就要用侧别，避免重复读 CampfireWorldPosition）。</summary>
        internal static float ComputeFleeRange(Kingdom kingdom, float x, Side side)
        {
            // 热路径（每个工人/弓箭手每帧调用）：城墙几何与主城坐标都来自 0.5 秒重建的缓存，
            // 这里只做浮点比较，不再读主城 transform、也不再遍历墙体列表。
            if (_wallGeoValid)
            {
                bool sideHasWall = _wallGeoHasCastle
                    ? (side == Side.Left ? _wallHasLeft : _wallHasRight)
                    : (_wallHasLeft || _wallHasRight);
                if (sideHasWall)
                {
                    float outerX = side == Side.Left ? _wallOuterLeft : _wallOuterRight;
                    if (side == Side.Left ? x >= outerX : x <= outerX) return 0f;   // 墙内：不需要避怪
                    return Mathf.Abs(x - outerX) * FleeRangeWallFactor;
                }
                if (_wallGeoHasCastle)
                    return Mathf.Abs(x - _wallGeoCastleX) * FleeRangeWallFactor;
                return InitialFleeRange;
            }
            try
            {
                if (HasCompletedWallOnSide(kingdom, side))
                {
                    if (IsInsideCompletedWalls(kingdom, x, side)) return 0f;   // 墙内：不需要避怪
                    if (TryGetOuterWallX(kingdom, side, out float outerX))
                        return Mathf.Abs(x - outerX) * FleeRangeWallFactor;
                }

                // 没有城墙可参照（刚开始还没建墙，或该侧城墙已被摧毁）：以主城为参照
                if (TryGetX(kingdom != null ? kingdom.castle : null, out float castleX))
                    return Mathf.Abs(x - castleX) * FleeRangeWallFactor;
            }
            catch { }
            return InitialFleeRange;
        }

        /// <summary>该侧是否有已完成城墙（施工中的不算；对侧的墙不算）。</summary>
        private static bool HasCompletedWallOnSide(Kingdom kingdom, Side side)
        {
            if (_wallGeoValid)
            {
                if (!_wallGeoHasCastle) return _wallHasLeft || _wallHasRight;
                return side == Side.Left ? _wallHasLeft : _wallHasRight;
            }
            float castleX;
            bool hasCastle = TryGetX(kingdom != null ? kingdom.castle : null, out castleX);
            for (int i = 0; i < _wallBounds.Count; i++)
            {
                WallBound b = _wallBounds[i];
                if (b.UnderConstruction) continue;
                if (hasCastle)
                {
                    if (side == Side.Left && b.X > castleX) continue;
                    if (side == Side.Right && b.X < castleX) continue;
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// 扫描全场“危险敌人”并缓存其世界 X。单位自带的 Scanner 探测半径固定约 6（Awake 时固定，
        /// 前向范围是硬编码常量），fleeRange 写得再大，超出 6 的敌人也探测不到——这就是“避怪距离不对”的根因。
        /// 这里改用 EnemyManager.AllEnemies 自行扫描，ShouldFlee 强制补丁只查这份缓存（仅 X 轴距离，与原生一致）。
        /// 过滤口径与原生 ShouldFlee 一致：正在消失/已撤退/拖着战利品回巢/已死亡的不算威胁；
        /// 任务建筑与巨蛇弱点等特殊标签不触发避怪；GreedGolem 不是 Enemy（继承 Workable），天然不在列表里。
        /// </summary>
        private static void RefreshFleeEnemies()
        {
            _fleeEnemyX.Clear();
            _fleeSideCacheValid = false;
            Kingdom kingdom = null;
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                kingdom = managers != null ? managers.kingdom : null;
                EnemyManager em = managers != null ? managers.enemies : null;
                if (kingdom == null || em == null) return;
                var all = em.AllEnemies;
                if (all == null || all.Count <= 0) return;

                if (_fleeEnemyBuffer == null || _fleeEnemyBuffer.Length < all.Count)
                    _fleeEnemyBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Enemy>(Math.Max(all.Count, 16));
                all.CopyTo(_fleeEnemyBuffer, 0);

                for (int i = 0; i < all.Count; i++)
                {
                    Enemy e = _fleeEnemyBuffer[i];
                    if (e == null) continue;
                    try
                    {
                        if (e.IsDespawning) continue;          // 正在消失（被打死/完成使命）
                        if (e.shouldRetreat) continue;         // 已决定撤回传送门
                        if (e.loot != null) continue;          // 已捡到金币/战利品回巢，不再构成威胁
                        Damageable d = e.damageable;
                        if (d != null)
                        {
                            if (d.isDead) continue;
                            // 死亡动画期间 isDead 可能还没置位：血量已空同样视为已死
                            if (d.hitPoints <= 0 && d.initialHitPoints > 0) continue;
                        }
                        // 任务建筑/巨蛇弱点被打上特殊标签，原生避怪不会对它们逃跑
                        if (e.CompareTag("QuestStructure") || e.CompareTag("SerpentWeakPoint")) continue;
                    }
                    catch { continue; }
                    if (!TryGetX(e, out float ex)) continue;
                    _fleeEnemyX.Add(ex);
                }
            }
            catch { }
            int n = _fleeEnemyX.Count;
            if (n == 0)
            {
                // 没有危险敌人时避怪粘滞没有任何意义；放在这里清理，避免热路径补丁为清理而多做互操作
                _stickyFleeArchers.Clear();
                return;
            }

            // 排序后 ShouldFlee 补丁用二分查找最近的敌人，把每个单位的 O(敌人数) 扫描降为 O(log 敌人数)
            _fleeEnemyX.Sort();

            // 敌人分侧缓存：按主城分界统计一次，之后 HasEnemyOnSide/Of 都是 O(1)
            bool hasCastle = TryGetX(kingdom != null ? kingdom.castle : null, out float divider);
            _fleeSideHasCastle = hasCastle;
            _fleeSideDivider = divider;
            if (!hasCastle)
            {
                // 与旧逻辑一致：取不到主城分界时，任一侧有敌人就视为两侧都有威胁
                _fleeHasEnemyLeft = true;
                _fleeHasEnemyRight = true;
            }
            else
            {
                int cut = 0;
                while (cut < n && _fleeEnemyX[cut] < divider) cut++;
                _fleeHasEnemyLeft = cut > 0;
                _fleeHasEnemyRight = cut < n;
            }
            _fleeSideCacheValid = true;
        }

        /// <summary>
        /// ShouldFlee 强制补丁的共用判据：以 ComputeFleeRange 动态阈值（墙外=距墙×1.2，墙内=0）为准，
        /// 若任一危险敌人与本单位的 X 轴距离小于该阈值则强制避怪。原生 ShouldFlee 有“手上有活就返回 false”的闸门，
        /// 导致工人在开工状态即使敌人逼近也不避怪、先朝工作点走——状态机里 Flee(8) 优先于 Work(2)，
        /// 这里强制返回 true 后，状态转移回调会自动 ResetWorkState(true) 干净卸活，不存在手动卸活的恢复难题。
        /// 不再依赖写 fleeRange 字段：该字段同时参与驻守落点计算，写动态值会把驻守位置推到城墙边。
        /// </summary>
        internal static void ForceFleeIfThreatened(float fleeRange, float x, ref bool result)
        {
            if (result || fleeRange <= 0f || _fleeEnemyX.Count == 0) return;
            // _fleeEnemyX 已排序：二分查找最近敌人，把 O(敌人数) 扫描降为 O(log 敌人数)。
            // 该函数每帧对每个工人/弓箭手都会调用，是避怪热路径里调用次数最多的一段。
            int count = _fleeEnemyX.Count;
            int idx = _fleeEnemyX.BinarySearch(x);
            float best;
            if (idx >= 0)
            {
                best = 0f;
            }
            else
            {
                idx = ~idx;
                best = float.MaxValue;
                if (idx < count) best = Mathf.Abs(_fleeEnemyX[idx] - x);
                if (idx > 0)
                {
                    float d = Mathf.Abs(_fleeEnemyX[idx - 1] - x);
                    if (d < best) best = d;
                }
            }
            if (best < fleeRange) result = true;
        }

        /// <summary>
        /// 该单位所在侧是否还有“进攻怪物”（危险敌人缓存中与单位同侧的敌人）。
        /// 分界与 AttackSideFromX 一致（主城 x）；主城取不到时保守返回 true（有敌人就视为有威胁）。
        /// 用于避怪粘滞：一旦该侧触发过避怪，在进攻怪物清零前不让工人外出工作。
        /// </summary>
        internal static bool HasEnemyOnSide(Kingdom kingdom, float x)
        {
            if (_fleeEnemyX.Count == 0) return false;
            if (_fleeSideCacheValid)
            {
                if (!_fleeSideHasCastle) return true;
                return x < _fleeSideDivider ? _fleeHasEnemyLeft : _fleeHasEnemyRight;
            }
            if (!TryGetX(kingdom != null ? kingdom.castle : null, out float divider)) return true;
            bool leftSide = x < divider;
            for (int i = 0; i < _fleeEnemyX.Count; i++)
            {
                bool enemyLeft = _fleeEnemyX[i] < divider;
                if (leftSide == enemyLeft) return true;
            }
            return false;
        }

        /// <summary>
        /// 指定侧是否还有“进攻怪物”（危险敌人缓存中位于该侧的敌人）。
        /// 回城驻守按“工人进入驻守时所在的一侧”判断，而不是每帧按当前位置重新分侧——
        /// 工人跑到主城另一侧后位置分侧会翻转，若跟着翻转会把“该侧怪物清零”误判成“另一侧清零”。
        /// </summary>
        internal static bool HasEnemyOnSideOf(Kingdom kingdom, Side side)
        {
            if (_fleeEnemyX.Count == 0) return false;
            if (_fleeSideCacheValid)
            {
                if (!_fleeSideHasCastle) return true;
                return side == Side.Left ? _fleeHasEnemyLeft : _fleeHasEnemyRight;
            }
            if (!TryGetX(kingdom != null ? kingdom.castle : null, out float divider)) return true;
            bool wantLeft = side == Side.Left;
            for (int i = 0; i < _fleeEnemyX.Count; i++)
            {
                if ((_fleeEnemyX[i] < divider) == wantLeft) return true;
            }
            return false;
        }

        private static readonly Dictionary<int, bool> _towerGuardSlotCache = new();  // 守卫槽实例ID→是否箭塔槽

        /// <summary>
        /// 判断守卫槽是否属于箭塔（只排除箭塔槽；城墙槽返回 false，继续走 MOD 避怪）。
        /// 优先用 GuardSlot.useOccupyTowerDistance，取不到时退回父级组件判断。
        /// </summary>
        internal static bool IsTowerGuardSlot(GuardSlot slot)
        {
            if (slot == null) return false;
            int id;
            try { id = slot.GetInstanceID(); }
            catch { return false; }
            if (_towerGuardSlotCache.TryGetValue(id, out bool cached)) return cached;

            bool isTower = false;
            try
            {
                if (slot.useOccupyTowerDistance)
                {
                    isTower = true;
                }
                else
                {
                    UnitSlotSyncer syncer = slot.parentSyncerRef;
                    GameObject go = syncer != null ? syncer.GetGO : null;
                    isTower = go != null && go.GetComponentInParent<Tower>() != null;
                }
            }
            catch { }

            _towerGuardSlotCache[id] = isTower;
            return isTower;
        }

        /// <summary>该工人当前是否处于“回城驻守”状态（含暂停工作的与纯驻守的）。</summary>
        internal static bool IsShelterWorker(Worker worker)
        {
            if (worker == null) return false;
            try { return _shelterWorkers.ContainsKey(worker.GetInstanceID()); }
            catch { return false; }
        }

        /// <summary>
        /// ShouldFlee 补丁里处理“已处于回城驻守”的工人：
        /// 该侧还有怪物 → 强制避怪并返回 true（由补丁直接短路）；该侧怪物清零 → 解除驻守并返回 false。
        /// </summary>
        internal static bool TryHandleShelterShouldFlee(Worker worker, Kingdom kingdom, ref bool result)
        {
            if (worker == null) return false;
            int id;
            try { id = worker.GetInstanceID(); }
            catch { return false; }

            ShelterWorkerState state;
            if (!_shelterWorkers.TryGetValue(id, out state)) return false;

            bool sideHasEnemies = HasEnemyOnSideOf(kingdom, state.Side);
            if (sideHasEnemies)
            {
                // 暂停期间一直避怪，绝不因“已回到城墙内”而放行。
                // 按当前工作状态同步 WorkPaused：工作没了就只驻守；驻守期间又拿到工作则纳入暂停保护。
                bool hasWork;
                try { hasWork = worker._currentWork != null || worker._queuedWork != null; }
                catch { hasWork = false; }
                state.WorkPaused = hasWork;

                result = true;
                return true;
            }

            _shelterWorkers.Remove(id);
            return false;
        }

        /// <summary>
        /// 状态选择器补丁用：回城驻守的工人已经进城（位于该侧已完成城墙内侧）时，
        /// 把目标状态改成游戏原生 Shelter(1)，让游戏自己完成驻守的站位与朝向，MOD 不再逐帧接管移动。
        /// 该侧没有已完成城墙、或 _targetSide 与驻守侧不一致时不改，避免跑向另一侧。
        /// 返回 true 表示已改写状态。
        /// </summary>
        internal static bool TryOverrideShelterBehaviour(Worker worker, ref int state)
        {
            if (worker == null) return false;
            int id;
            try { id = worker.GetInstanceID(); }
            catch { return false; }

            ShelterWorkerState paused;
            if (!_shelterWorkers.TryGetValue(id, out paused)) return false;

            // 已交还原生 Shelter 的工人：只要目标侧仍是驻守侧，直接沿用原生 Shelter。
            // 原实现会在状态选择器里对每个驻守工人每帧重读位置并遍历墙体列表，血月期间开销很大；
            // 交接后站位由游戏负责，无需重复校验城墙。
            if (paused.HandedOver)
            {
                try
                {
                    if (worker._targetSide != paused.Side) return false;
                }
                catch { return false; }
                state = WorkerBehaviourShelter;
                return true;
            }

            Managers managers = SingletonMonoBehaviour<Managers>.Inst;
            Kingdom kingdom = managers != null ? managers.kingdom : null;
            if (kingdom == null) return false;
            if (!TryGetX(worker, out float x)) return false;
            if (!HasCompletedWallOnSide(kingdom, paused.Side)) return false;
            if (!IsInsideCompletedWalls(kingdom, x, paused.Side)) return false;

            // 只有工人的驻守侧与当前所在侧一致时才交回原生 Shelter：
            // 原生落点用的是 _targetSide，两者不一致时原生会把工人从当前侧一路带去另一侧。
            try { if (worker._targetSide != paused.Side) return false; } catch { return false; }

            paused.HandedOver = true;   // 移动/站位交还游戏原生，直到该侧怪物清零
            state = WorkerBehaviourShelter;
            return true;
        }

        /// <summary>
        /// “回城波”：若本工人与某个正在避怪回城的工人同侧，且坐标与其相等或更靠外
        /// （右侧更外=更大的 X，左侧更外=更小的 X），立即也切换回城。
        /// 取该侧所有回城工人中最靠内的 X 作为分界线，保证没有人落在回城队伍外侧继续干活。
        /// </summary>
        internal static bool ShouldJoinShelter(Worker self, Side side, float x)
        {
            if (self == null || _shelterWorkers.Count == 0) return false;
            // 每帧最多遍历一次驻守列表，得到左右两侧“回城队伍最内侧 X”。
            // 原实现对每个工人再遍历一遍全部驻守工人并逐个读 transform，是 O(工人×驻守) 的互操作调用，
            // 血月期间几乎所有工人都在驻守时会造成每帧数万次原生调用，是主要卡顿来源。
            RefreshShelterLineCacheIfNeeded();
            bool hasLine = side == Side.Right ? _shelterLineHasRight : _shelterLineHasLeft;
            if (!hasLine) return false;
            float line = side == Side.Right ? _shelterLineRight : _shelterLineLeft;
            return side == Side.Right ? x >= line : x <= line;
        }

        /// <summary>
        /// 重建回城队伍分界线：左侧取驻守工人中最大的 X（最内侧），右侧取最小的 X。
        /// 缓存按帧失效，本帧内最多扫描一次驻守列表。
        /// </summary>
        private static void RefreshShelterLineCacheIfNeeded()
        {
            int frame = Time.frameCount;
            if (_shelterLineFrame == frame) return;
            _shelterLineFrame = frame;
            _shelterLineHasLeft = false;
            _shelterLineHasRight = false;
            _shelterLineLeft = 0f;
            _shelterLineRight = 0f;
            foreach (KeyValuePair<int, ShelterWorkerState> kv in _shelterWorkers)
            {
                ShelterWorkerState state = kv.Value;
                Worker other = state.Worker;
                if (other == null) continue;
                if (!TryGetX(other, out float ox)) continue;
                if (state.Side == Side.Left)
                {
                    if (!_shelterLineHasLeft || ox > _shelterLineLeft)
                    {
                        _shelterLineLeft = ox;
                        _shelterLineHasLeft = true;
                    }
                }
                else
                {
                    if (!_shelterLineHasRight || ox < _shelterLineRight)
                    {
                        _shelterLineRight = ox;
                        _shelterLineHasRight = true;
                    }
                }
            }
        }

        /// <summary>
        /// 暂停工作避怪时的 ResetWorkState 接管：只把当前工作挪回 _queuedWork 并清掉工作动画，
        /// 不调用 Workable.CancelWork（不释放工作位占用）、不调用 Kingdom.ReassignWork（不让别的工人接走）。
        /// 返回 true 表示已自行处理，跳过原生方法。
        /// </summary>
        internal static bool TryPauseResetWorkState(Worker worker, bool keepWork)
        {
            if (worker == null || !keepWork) return false;
            try
            {
                ShelterWorkerState state;
                if (!_shelterWorkers.TryGetValue(worker.GetInstanceID(), out state) || !state.WorkPaused) return false;
            }
            catch { return false; }
            try
            {
                Workable current = worker._currentWork;
                if (current != null)
                {
                    // 与原生 ResetWorkState 一致：清掉推/锤/砍树三个工作动画布尔值，避免带着干活动画跑动
                    try
                    {
                        AnimationSync sync = worker._animSyncRef;
                        Animator animator = worker._animator;
                        if (sync != null && animator != null)
                        {
                            sync.SetAndSendAnimationBool(animator, Worker.APPush, false);
                            sync.SetAndSendAnimationBool(animator, Worker.APHammer, false);
                            if (worker._targetTool != null)
                                sync.SetAndSendAnimationBool(animator, Worker.APChopTree, false);
                        }
                    }
                    catch { }

                    // 关键：工作只“挪到队列里”，仍归本工人所有；工作位的 _currentActors 仍保留本工人
                    worker._queuedWork = current;
                    worker._currentWork = null;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 进入回城驻守：记录驻守侧和驻守点，加入粘滞集合，直到该侧进攻怪物清零。
        /// 有工作的工人同时把工作暂停（挪进 _queuedWork，不取消、别的工人接不走）；
        /// 没工作的工人也纳入统一驻守控制，避免原生 Flee 把落点算到另一侧/地图边界而一直往另一侧跑。
        /// </summary>
        internal static void EnsureShelter(Worker worker, Kingdom kingdom, Side side, float x, bool workPaused)
        {
            if (worker == null) return;
            try
            {
                int id = worker.GetInstanceID();
                ShelterWorkerState state;
                if (_shelterWorkers.TryGetValue(id, out state))
                {
                    if (workPaused) state.WorkPaused = true;
                    return;
                }
                if (!TryComputeShelterStationX(kingdom, worker, side, x, out float stationX, out bool usedWall)) return;
                _shelterWorkers[id] = new ShelterWorkerState
                {
                    Worker = worker,
                    Side = side,
                    StationX = stationX,
                    UsedWall = usedWall,
                    WorkPaused = workPaused,
                };
            }
            catch { }
        }

        /// <summary>
        /// 计算驻守点 X（城墙内侧）：
        /// 1) 该侧有已完成城墙时，以最外层墙的外沿为界，向内 6~9 格（与原生落点公式一致）；
        /// 2) 该侧还没建墙/墙被摧毁时，以主城为参照，在本侧（敌人所在的那一侧）靠主城 6~9 格处驻守，
        ///    不跨到主城另一侧——跨侧会让工人看起来一直往另一侧跑；
        /// 3) 连主城都取不到时返回 false，此时不接管移动，退化为原生行为。
        /// 另外做“不许向墙外移动”的钳制：工人若已比驻守点更靠内侧，就停在原地，避免到达城墙后又向外跑。
        /// </summary>
        private static bool TryComputeShelterStationX(Kingdom kingdom, Worker worker, Side side, float selfX, out float stationX, out bool usedWall)
        {
            stationX = selfX;
            usedWall = false;
            float baseX = 0f;
            bool hasWall = HasCompletedWallOnSide(kingdom, side) && TryGetOuterWallX(kingdom, side, out baseX);
            usedWall = hasWall;
            if (!hasWall)
            {
                // 没有城墙：以主城为参照（与 ComputeFleeRange 的兜底口径一致），在本侧靠主城处驻守
                if (!TryGetX(kingdom != null ? kingdom.castle : null, out baseX)) return false;
            }

            float range = InitialFleeRange;
            try { range = Mathf.Max(1f, worker.fleeRange); } catch { }
            float offset = range + UnityEngine.Random.value * 3f;   // 与原生 Random.Range(fleeRange, fleeRange+3) 一致
            int sign = side == Side.Left ? -1 : 1;
            // 有墙：从外墙外沿向内退；没墙：以主城为参照、仍待在“本侧”（不能退到主城另一侧，否则会表现为一直往另一侧跑）
            stationX = hasWall ? baseX - sign * offset : baseX + sign * offset;

            // 不许向墙外移动：工人已经比驻守点更靠内时，驻守点就用当前位置
            if (side == Side.Right) stationX = Mathf.Min(stationX, selfX);
            else stationX = Mathf.Max(stationX, selfX);
            return true;
        }

        /// <summary>
        /// 逐帧维持回城驻守工人的移动：把目标钉在驻守点、速度保持 runSpeed。
        /// 原生 Flee 在“安全/接近落点”时会切成 walkSpeed，状态机重入 Flee 时还会重算落点；
        /// 每帧纠正可以避免“一跑一走”，也能在城墙内侧挡住任何朝墙外的新目标。
        /// </summary>
        private static void UpdateShelterWorkers()
        {
            Managers managers = SingletonMonoBehaviour<Managers>.Inst;
            Kingdom kingdom = managers != null ? managers.kingdom : null;
            if (kingdom == null)
            {
                _shelterWorkers.Clear();
                _towerGuardSlotCache.Clear();
                _shelterLineFrame = -1;
                return;
            }

            bool leftHasEnemies = HasEnemyOnSideOf(kingdom, Side.Left);
            bool rightHasEnemies = HasEnemyOnSideOf(kingdom, Side.Right);

            _shelterRemoveBuffer.Clear();
            foreach (KeyValuePair<int, ShelterWorkerState> kv in _shelterWorkers)
            {
                int id = kv.Key;
                ShelterWorkerState state = kv.Value;
                Worker worker = state.Worker;
                if (worker == null) { _shelterRemoveBuffer.Add(id); continue; }
                try
                {
                    bool enemiesLeft = state.Side == Side.Left ? leftHasEnemies : rightHasEnemies;
                    if (!enemiesLeft)
                    {
                        // 该侧进攻怪物清零：恢复工作（状态机下一 tick 会转回 Work，从 _queuedWork 继续）
                        _shelterRemoveBuffer.Add(id);
                        continue;
                    }

                    // 已交还游戏原生：站位/移动由原生 Flee/Shelter 负责，直到该侧怪物清零。
                    // 放在 WorkPaused 同步之前，省掉已交接工人每帧两次互操作读取。
                    if (state.HandedOver) continue;

                    // 工作被游戏判定失效时不再暂停工作，但继续驻守到该侧清零
                    if (state.WorkPaused)
                    {
                        bool hasWork;
                        try { hasWork = worker._currentWork != null || worker._queuedWork != null; }
                        catch { hasWork = false; }
                        if (!hasWork) state.WorkPaused = false;
                    }

                    if (!TryGetX(worker, out float x)) { _shelterRemoveBuffer.Add(id); continue; }

                    bool targetSideMatches;
                    try { targetSideMatches = worker._targetSide == state.Side; }
                    catch { targetSideMatches = false; }

                    // 城墙被打掉后原驻守点失效：移动交还原生（原生按 GetBorderSideIntact 重算落点）。
                    // 原生 Flee 用 _targetSide 算落点，与当前侧不一致时会跨侧跑，这类工人改为退回主城参照继续由 MOD 控制。
                    if (state.UsedWall && !HasCompletedWallOnSide(kingdom, state.Side))
                    {
                        if (targetSideMatches)
                        {
                            state.HandedOver = true;
                            continue;
                        }
                        if (TryComputeShelterStationX(kingdom, worker, state.Side, x, out float fallbackX, out _))
                        {
                            state.StationX = fallbackX;
                            state.UsedWall = false;
                        }
                    }

                    Mover mover = worker._mover;
                    if (mover == null) { _shelterRemoveBuffer.Add(id); continue; }

                    float runSpeed = worker.runSpeed;
                    float dist = Mathf.Abs(state.StationX - x);
                    bool moving = mover.movingToGoal;
                    if (dist > ShelterArriveMargin)
                    {
                        bool needRetarget = !moving
                            || Mathf.Abs(mover._goalPosition - state.StationX) > ShelterGoalTolerance
                            || mover.goalSpeed < runSpeed - 0.01f
                            || IsGoalOutward(mover._goalPosition, state.StationX, state.Side);
                        if (needRetarget) mover.SetGoal(state.StationX, runSpeed);   // 始终奔跑，不走路
                    }
                    else
                    {
                        // 已到驻守点：压住移动；若驻守点按城墙算的且目标侧一致，此后站位交还游戏原生
                        if (moving) mover.SetGoal(state.StationX, 0f);
                        if (state.UsedWall && targetSideMatches) state.HandedOver = true;
                    }
                }
                catch
                {
                    _shelterRemoveBuffer.Add(id);
                }
            }

            for (int i = 0; i < _shelterRemoveBuffer.Count; i++)
                _shelterWorkers.Remove(_shelterRemoveBuffer[i]);
            _shelterRemoveBuffer.Clear();
        }

        /// <summary>目标点是否位于驻守点的“墙外”方向（右侧墙外 X 更大，左侧墙外 X 更小）。</summary>
        private static bool IsGoalOutward(float goalX, float stationX, Side side)
        {
            return side == Side.Right
                ? goalX > stationX + ShelterArriveMargin
                : goalX < stationX - ShelterArriveMargin;
        }

        /// <summary>
        /// 修正位于墙体内部的弓箭手本体：仅处理守墙状态（ShouldGoToWall 或已在守卫槽）的弓箭手。
        /// 根因：游戏原生bug导致 _guardDepth 守卫深度漂移为负值且不再恢复，
        /// 目标站位 = 墙x ± (最小间距 + 深度×单位间距 + 随机偏移)，负深度会吃掉与墙间距，使弓箭手站进墙体内部。
        /// 治本方案：负深度钳制回 0，再把墙内弓箭手移出。
        /// </summary>
        private void FixArchersInsideWalls(Kingdom kingdom, float castleX)
        {
            try
            {
                Il2CppSystem.Collections.Generic.ICollection<Archer> archers = kingdom.Archers;
                if (archers == null) return;
                int count = archers.Count;
                if (count <= 0) return;
                if (_archerBuffer == null || _archerBuffer.Length < count)
                    _archerBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Archer>(Math.Max(count, 64));
                var arr = _archerBuffer;
                archers.CopyTo(arr, 0);
                for (int i = 0; i < count; i++)
                {
                    Archer a = arr[i];
                    if (a == null) continue;

                    // 只处理守墙状态的弓箭手
                    bool defending = false;
                    try { defending = a.ShouldGoToWall() || a.inGuardSlot; } catch { }
                    if (!defending) continue;

                    Vector3 pos;
                    try { pos = a.transform.position; } catch { continue; }

                    // 治本：守卫深度为负时钳制回 0，目标站位即恢复到墙后正常距离
                    try
                    {
                        int depth = a._guardDepth;
                        if (depth < 0) a._guardDepth = 0;
                    }
                    catch { }

                    // 治标：已站在墙体内的弓箭手立即移出到墙后
                    if (TryFixInsideWall(pos.x, castleX, out float newX, out float wallX))
                    {
                        try
                        {
                            a.transform.position = new Vector3(newX, pos.y, pos.z);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        internal static bool TryGetX<T>(T component, out float x) where T : Component
        {
            x = 0f;
            try { if (component == null) return false; x = component.transform.position.x; return true; }
            catch { return false; }
        }

        // ==================== 避怪阈值维护（城墙边界缓存 + ShouldFlee 强制补丁） ====================

        /// <summary>
        /// 刷新 ShouldFlee 强制补丁所需的城墙边界缓存（每 0.5 秒重建，建墙/破墙后尽快生效）。
        /// 不再往 Worker/Archer 的 fleeRange 字段写动态值：游戏还用该字段计算驻守/避怪落点
        /// （落点 = 城墙内侧 Random.Range(fleeRange, fleeRange+3)），写入动态值会导致工人驻守位置贴墙。
        /// 动态避怪阈值改由 ComputeFleeRange 在补丁内直接计算。
        /// </summary>
        private void RefreshWallBounds()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return;
                CollectWallBounds(kingdom);
            }
            catch { }
        }

        /// <summary>
        /// 传送门被摧毁后（某侧已无任何传送门）把长期驻守在该侧的工人改派到另一侧。
        /// 只改 Worker._targetSide——它只决定工人在 Shelter/待机时蹲哪一侧城墙（游戏在
        /// Worker.Behaviour 里用它算避难点）；工作分配、_currentWork/_queuedWork、队形、拾取目标一律不动，
        /// 因此工人仍可来该侧工作，改派跑向另一侧的过程中也照常接活。
        /// 判定依据是 Kingdom.closestPortal：传送门被摧毁时 Portal.Crumble 会 RemovePortal 并销毁对象，
        /// Kingdom 随即重算左右最近传送门，该侧变成 null。只有“恰好一侧没有传送门、另一侧还有”时才改派，
        /// 两侧都没有传送门时保持原样，避免工人来回改派。改派是事件驱动的：传送门被毁时全量处理一次，
        /// 之后新生成/读档恢复/被游戏改写所属侧的工人由 Worker.OnEnable、Worker.SetWorkerSide 补丁即时写死，
        /// 不再周期性扫描工人。
        /// </summary>
        private static void ReassignStationSideAfterPortalDestroyed()
        {
            try
            {
                Side? destroyedSide = GetMissingPortalSide();
                if (destroyedSide == null)
                {
                    // 两侧都有门（或两侧都没门）：清空事件状态，下一次真正的单侧缺门事件可重新处理
                    _pendingMissingPortalSide = null;
                    _missingPortalStreak = 0;
                    _handledMissingPortalSide = null;
                    return;
                }
                if (destroyedSide == _handledMissingPortalSide) return;   // 该事件已处理，新增工人由 OnEnable 补丁负责
                if (_pendingMissingPortalSide != destroyedSide)
                {
                    // 第一次看到该侧缺门：先观察一次，避免传送门切换瞬间的瞬态 null 直接改派整侧驻军
                    _pendingMissingPortalSide = destroyedSide;
                    _missingPortalStreak = 1;
                    return;
                }
                if (++_missingPortalStreak < 2) return;   // 连续两次（约 4 秒）确认后才执行

                _handledMissingPortalSide = destroyedSide;
                Side targetSide = destroyedSide.Value == Side.Left ? Side.Right : Side.Left;

                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return;
                var workers = kingdom.Workers;
                if (workers == null || workers.Count <= 0) return;
                if (_stationWorkerBuffer == null || _stationWorkerBuffer.Length < workers.Count)
                    _stationWorkerBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker>(Math.Max(workers.Count, 16));
                workers.CopyTo(_stationWorkerBuffer, 0);

                int count = workers.Count;
                int changed = 0;
                for (int i = 0; i < count; i++)
                {
                    Worker w = _stationWorkerBuffer[i];
                    if (w == null) continue;
                    try
                    {
                        if (w._targetSide != destroyedSide.Value) continue;
                        w._targetSide = targetSide;   // 仅切驻守侧，其它状态一概不碰
                        changed++;
                    }
                    catch { }
                }
                if (changed > 0)
                    ModPerf.Note("驻守侧改派：" + (destroyedSide.Value == Side.Left ? "左侧" : "右侧")
                        + "无传送门，" + changed + " 名工人改到" + (targetSide == Side.Left ? "左侧" : "右侧"));
            }
            catch { }
        }

        /// <summary>
        /// 工人启用（读档恢复/新生成）时立即按当前传送门状态写死驻守侧。
        /// 原生 OnEnable 会先按城堡位置初始化 _targetSide，这里紧接着纠正，避免工人先跑向旧驻守侧、
        /// 直到夜间重新决策才绕回来（周期检测只改值，无法打断已经开始的那段移动）。
        /// </summary>
        internal static void ApplyStationSideToWorker(Worker worker)
        {
            if (worker == null || _nativeBehaviorOnly) return;
            try
            {
                Side? missingSide = GetMissingPortalSide();
                if (missingSide == null) return;
                if (worker._targetSide == missingSide.Value)
                    worker._targetSide = missingSide.Value == Side.Left ? Side.Right : Side.Left;
            }
            catch { }
        }

        /// <summary>恰好一侧没有传送门、另一侧还有时返回该缺失侧；两侧都有或都没有时返回 null。</summary>
        private static Side? GetMissingPortalSide()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return null;
                Sided<Portal> portals = kingdom.closestPortal;
                if (portals == null) return null;
                Portal left, right;
                try { left = portals.left; } catch { return null; }
                try { right = portals.right; } catch { return null; }
                if (left == null && right != null) return Side.Left;
                if (right == null && left != null) return Side.Right;
                return null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把“已分配但还没开始”的排队工作改派给离工作点最近的空闲工人。
        /// 原版 ActorTracker 按工人集合的固定顺序分配，先入队/先遍历的工人先接活，
        /// 经常出现远处的工人拿到工作、近处的空闲工人反而没活。
        /// 这里只动 _queuedWork（未开工），不打断已经在做的工作。
        /// </summary>
        private static void RebalanceQueuedWork()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null) return;
                var workers = kingdom.Workers;
                if (workers == null) return;
                int count = workers.Count;
                if (count <= 1) return;

                if (_balanceWorkerBuffer == null || _balanceWorkerBuffer.Length < count)
                    _balanceWorkerBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker>(Math.Max(count, 16));
                workers.CopyTo(_balanceWorkerBuffer, 0);

                // 先筛一次“可接活的空闲工人”池，供本轮所有排队工作共用。
                // 原实现在每个排队工作上重复检查全部工人的空闲状态，是 O(n²) 的互操作调用；
                // 筛成池后内层只剩浮点距离比较，1 秒一轮也不会形成帧尖峰。
                if (_balanceIdleBuffer == null || _balanceIdleBuffer.Length < count)
                    _balanceIdleBuffer = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Worker>(Math.Max(count, 16));
                if (_balanceIdleX == null || _balanceIdleX.Length < count)
                    _balanceIdleX = new float[count];

                int idleCount = 0;
                for (int j = 0; j < count; j++)
                {
                    Worker candidate = _balanceWorkerBuffer[j];
                    if (candidate == null) continue;
                    bool idle;
                    try { idle = candidate._currentWork == null && candidate._queuedWork == null; }
                    catch { idle = false; }
                    if (!idle) continue;                              // 只考虑完全空闲的工人
                    if (IsShelterWorker(candidate)) continue;          // 暂停工作避怪的工人不接受新活
                    try { if (candidate.HasEmbarkableTarget()) continue; } catch { }
                    float candidateX;
                    if (!TryGetX(candidate, out candidateX)) continue;
                    _balanceIdleBuffer[idleCount] = candidate;
                    _balanceIdleX[idleCount] = candidateX;
                    idleCount++;
                }

                for (int i = 0; i < count && idleCount > 0; i++)
                {
                    Worker holder = _balanceWorkerBuffer[i];
                    if (holder == null) continue;
                    // 暂停工作避怪的工人：_queuedWork 里是“暂停掉、仍归它所有”的工作，不能被就近改派抢走
                    if (IsShelterWorker(holder)) continue;

                    Workable job;
                    bool holderBusyWithOther;
                    try
                    {
                        job = holder._queuedWork;
                        holderBusyWithOther = holder._currentWork != null;
                    }
                    catch { continue; }
                    if (job == null || holderBusyWithOther) continue;   // 已在干活的不打断，改派只针对尚未开工的排队工作

                    float jobX, holderX;
                    if (!TryGetX(job, out jobX) || !TryGetX(holder, out holderX)) continue;
                    float holderDist = Mathf.Abs(jobX - holderX);

                    Worker best = null;
                    float bestDist = holderDist;
                    int bestSlot = -1;
                    for (int j = 0; j < idleCount; j++)
                    {
                        Worker candidate = _balanceIdleBuffer[j];
                        if (candidate == null) continue;                  // 本轮已被前面的工作改派走
                        float d = Mathf.Abs(jobX - _balanceIdleX[j]);
                        if (d < bestDist - WorkBalanceMargin)
                        {
                            bestDist = d;
                            best = candidate;
                            bestSlot = j;
                        }
                    }
                    if (best == null) continue;

                    // 走游戏自己的取消/接活接口，保证工作位占用记录同步
                    try { job.CancelWork(holder); }
                    catch { continue; }
                    try { if (holder._queuedWork == job) holder._queuedWork = null; } catch { }

                    bool available;
                    try { available = job.JobAvailable(); } catch { available = true; }
                    if (!available) continue;    // 工作位此刻不可用，留给游戏原生重分配

                    try { best.AssignJob(job); } catch { }
                    if (bestSlot >= 0) _balanceIdleBuffer[bestSlot] = null;   // 已接活，移出候选池
                }
            }
            catch { }
        }

        // ==================== 攻门（付费冲锋）小队优先级 ====================

        /// <summary>
        /// 骑士“高级程度”评分：先看 GameObject tag（侍从 "Squire" / 晋升骑士 "Knight"），
        /// 同级再看是否已拿到铁甲（NeedsArmor 为 false 表示已穿甲，含铁剑）。
        /// tag 权重 2 略高：游戏正是用 tag 区分侍从与骑士；
        /// 铁甲权重 1 作同级细分——两者都相同时才退回按距离比较。
        /// 不能用 _wasPromoted 判断：该字段只在 Knight.OnKnightPromote 里给“被替换下场的旧侍从”置位，
        /// 而 Knight.OnEnable 又会把它清零，活着的骑士此字段恒为 false。
        /// </summary>
        internal static int KnightAdvancedScore(Knight k)
        {
            if (k == null) return 0;
            int score = 0;
            try { if (k.CompareTag("Knight")) score += 2; } catch { }
            try { if (!k.NeedsArmor) score += 1; } catch { }
            return score;
        }

        /// <summary>是否为“高级骑士”（用铁剑晋升的骑士）：tag 为 Knight 或已穿铁甲。</summary>
        internal static bool IsAdvancedKnight(Knight k)
        {
            return KnightAdvancedScore(k) > 0;
        }

        /// <summary>
        /// 付费攻门时挑选出动小队：先比人数（满员优先），人数相同优先高级骑士，再比距离（更近优先）。
        /// 原版在 Kingdom.Knights 哈希集上遍历、只按弓箭手人数取最大值，人数相同则"后遍历者"胜出，
        /// 顺序随机且不看骑士等级。
        /// </summary>
        public static void PrepareChargePick(PayableBorder border)
        {
            _chargeBestId = -1;
            _chargeHasPick = false;
            _chargePickActive = true;
            _chargePicking = true;
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom == null || border == null) return;

                var knights = kingdom.Knights;
                if (knights == null || knights.Count <= 0) return;

                float borderX;
                if (!TryGetX(border, out borderX)) return;
                float range = border.knightRange;

                var arr = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Knight>(knights.Count);
                knights.CopyTo(arr, 0);

                int bestCount = -1;
                int bestScore = -1;
                float bestDist = float.MaxValue;

                for (int i = 0; i < arr.Length; i++)
                {
                    Knight k = arr[i];
                    if (k == null) continue;
                    if (!k.CanCharge()) continue;   // 状态/队形/弓箭手/传送门条件
                    if (!TryGetX(k, out float kx)) continue;
                    float dist = Mathf.Abs(kx - borderX);
                    if (dist > range) continue;

                    int count;
                    try { count = k.numArchers; } catch { count = 0; }
                    if (count <= 0) continue;
                    int score = KnightAdvancedScore(k);

                    bool better;
                    if (count != bestCount) better = count > bestCount;
                    else if (score != bestScore) better = score > bestScore;
                    else better = dist < bestDist;
                    if (!better) continue;

                    bestCount = count;
                    bestScore = score;
                    bestDist = dist;
                    _chargeBestId = k.GetInstanceID();
                    _chargeHasPick = true;
                }
            }
            catch { }
            finally { _chargePicking = false; }
        }

        /// <summary>PayableBorder.Pay 结束：关闭过滤，后续付钱不受本次选人影响（可连续出动）。</summary>
        public static void FinishChargePick()
        {
            _chargePickActive = false;
        }

        /// <summary>
        /// 过滤是否有效：仅在 PayableBorder.Pay 执行期间生效。
        /// 不能延长到付钱之后——否则其余骑士的 CanCharge 被判 false，
        /// 游戏会认为该侧暂无可用小队而短暂禁止继续付钱，破坏原版的连续出动节奏。
        /// </summary>
        private static bool ChargeFilterActive()
        {
            if (_chargePicking) return false;
            if (!_chargePickActive) return false;
            return _chargeHasPick;   // 实例 ID 可能是负数，不能用 "_chargeBestId >= 0" 判定“是否有选中”
        }

        private static int SafeId(Knight k)
        {
            try { return k != null ? k.GetInstanceID() : -1; } catch { }
            return -1;
        }

        /// <summary>Pay 遍历骑士期间，只让选中的小队通过 CanCharge。</summary>
        public static bool AllowChargeCandidate(Knight k)
        {
            if (!ChargeFilterActive()) return true;
            return SafeId(k) == _chargeBestId;
        }

        /// <summary>
        /// 位置是否在该侧已完成的城墙内侧（以最外层已完成城墙为界；该侧没有城墙时以主城为界，等同墙外）。
        /// 施工中的城墙（_workableBuilding.UnderConstruction）不参与判断。
        /// </summary>
        private static bool IsInsideCompletedWalls(Kingdom kingdom, float x, Side side)
        {
            if (!TryGetOuterWallX(kingdom, side, out float outerX)) return false;
            return side == Side.Left ? x >= outerX : x <= outerX;
        }

        /// <summary>
        /// 按主城（城堡）位置把坐标分到左右侧——与怪物分侧口径完全一致。
        /// 取不到城堡位置时退回露营火堆位置兜底。
        /// </summary>
        internal static Side AttackSideFromX(Kingdom kingdom, float x)
        {
            // 主城坐标随城墙几何一起缓存（0.5 秒刷新），热路径不再每个单位每帧读 transform
            if (_wallGeoValid && _wallGeoHasCastle)
                return x < _wallGeoCastleX ? Side.Left : Side.Right;
            float divider;
            if (TryGetX(kingdom != null ? kingdom.castle : null, out divider))
                return x < divider ? Side.Left : Side.Right;
            return SideFromX(kingdom, x);
        }

        /// <summary>
        /// 取该侧城墙外沿 X：只统计城堡该侧（左侧 X &lt; 城堡X、右侧 X &gt; 城堡X）的墙，
        /// 左侧取最左墙的左边缘、右侧取最右墙的右边缘；该侧还没有城墙时退回城堡位置（主城旁），
        /// 避免拿另一侧的城墙当参照。
        /// </summary>
        private static bool TryGetOuterWallX(Kingdom kingdom, Side side, out float x)
        {
            x = 0f;
            if (_wallGeoValid)
            {
                if (_wallGeoHasCastle)
                {
                    bool sideHasWall = side == Side.Left ? _wallHasLeft : _wallHasRight;
                    if (sideHasWall)
                    {
                        x = side == Side.Left ? _wallOuterLeft : _wallOuterRight;
                        return true;
                    }
                    // 该侧没有城墙时退回城堡位置（调用方用 HasCompletedWallOnSide 区分“无墙”）
                    x = _wallGeoCastleX;
                    return true;
                }
                if (_wallHasLeft || _wallHasRight)
                {
                    x = side == Side.Left ? _wallOuterLeft : _wallOuterRight;
                    return true;
                }
                return false;
            }

            float castleX;
            bool hasCastle = TryGetX(kingdom != null ? kingdom.castle : null, out castleX);
            int n = _wallBounds.Count;
            bool found = false;
            float best = 0f;
            for (int i = 0; i < n; i++)
            {
                WallBound b = _wallBounds[i];
                if (b.UnderConstruction) continue;   // 墙沿只按已完成城墙计算
                // 只统计城堡这一侧的墙：对侧的墙不能作为本侧的参照
                if (hasCastle)
                {
                    if (side == Side.Left && b.X > castleX) continue;
                    if (side == Side.Right && b.X < castleX) continue;
                }
                float edge = side == Side.Left ? b.X - b.HalfW : b.X + b.HalfW;
                if (!found || (side == Side.Left ? edge < best : edge > best))
                {
                    best = edge;
                    found = true;
                }
            }
            if (found)
            {
                x = best;
                return true;
            }
            // 该侧没有城墙（或尚未建成）时退回城堡位置：调用方需先用 HasCompletedWallOnSide 区分“无墙”的情况
            if (hasCastle)
            {
                x = castleX;
                return true;
            }
            return false;
        }

        /// <summary>按露营火堆位置判断世界坐标位于地图哪一侧。</summary>
        internal static Side SideFromX(Kingdom kingdom, float x)
        {
            float divider = 0f;
            try { divider = kingdom.CampfireWorldPosition; } catch { }
            return x < divider ? Side.Left : Side.Right;
        }

        /// <summary>与地图覆盖层一致的可运行状态：读档/开场/退出之外均执行（含菜单，此时仅溢出存入照常生效）。</summary>
        private static bool IsOverlayVisible()
        {
            try
            {
                Managers m = SingletonMonoBehaviour<Managers>.Inst;
                if (m == null) return false;
                Game g = m.game;
                if (g == null) return false;
                var s = g.state;
                return s != Game.State.Loading && s != Game.State.Intro && s != Game.State.Quitting;
            }
            catch { return false; }
        }

        private static bool IsMenuOpen()
        {
            try
            {
                Managers m = SingletonMonoBehaviour<Managers>.Inst;
                if (m == null) return false;
                Game g = m.game;
                return g != null && (g.state & Game.State.Menu) != 0;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 摇铃后 NPC 立即上船：游戏给单位指派上船目标（SetEmbarkableTarget）是摇铃召唤的唯一途径，
    /// 此处若目标是船且单位为工人/弓箭手/骑士（摇铃只召唤这三类），把单位加入待登船队列，
    /// 由本组件的 Update 在下一帧执行 Embark，省去跑动。
    /// 玩家无这三类组件，天然不受影响；随从弓箭手由骑士上船时指派，同样被本补丁传送。
    /// 不能在这里直接 Embark：读档恢复乘客时游戏紧跟着自己也会调用 Embark，重复调用会重复占座，
    /// 下船时同一单位被处理两次，导致整船人卡在码头。延后一帧后若已登船就跳过。
    /// 开关关闭时补丁直接放行。
    /// </summary>
    [HarmonyPatch(typeof(Embarkee), nameof(Embarkee.SetEmbarkableTarget))]
    public static class EmbarkeeInstantBoardPatch
    {
        /// <summary>摇铃选人配额：超过所选人数的单位不指派上船目标（返回 false 跳过原生方法）。</summary>
        public static bool Prefix(Embarkee __instance, Embarkable embarkable)
        {
            return FeatureBehaviour.BellQuotaAllows(__instance, embarkable);
        }

        public static void Postfix(Embarkee __instance, Embarkable embarkable)
        {
            if (!ModWindowBehaviour.BellInstantBoard) return;
            if (__instance == null || embarkable == null) return;
            try
            {
                // 仅响应以"船"为目标的指派（排除舰队小艇等其他 Embarkable）
                if (embarkable._owner == null || embarkable._owner.TryCast<Boat>() == null) return;
                // 玩家与其他单位无这三类组件，不会被误传送
                if (__instance.GetComponent<Worker>() == null
                    && __instance.GetComponent<Archer>() == null
                    && __instance.GetComponent<Knight>() == null) return;
                if (__instance.IsEmbarked) return;
                FeatureBehaviour._pendingInstantBoards.Add(__instance);
            }
            catch { }
        }
    }

    /// <summary>游戏重新分配守墙弓箭手后立即取消排队，避免出现短暂的远距离站位。</summary>
    [HarmonyPatch(typeof(Kingdom), nameof(Kingdom.DistributeArchers))]
    public static class WallQueueArcherDistributionPatch
    {
        public static void Postfix(Kingdom __instance)
        {
            FeatureBehaviour.DisableWallQueueing(__instance);
        }
    }

    /// <summary>游戏重排骑士 rank 后立即取消骑士排队，保证骑士小队也站在墙后最近的一排。</summary>
    [HarmonyPatch(typeof(Kingdom), nameof(Kingdom.RankKnights))]
    public static class WallQueueKnightRankPatch
    {
        public static void Postfix(Kingdom __instance)
        {
            FeatureBehaviour.DisableWallQueueing(__instance);
        }
    }

    /// <summary>
    /// 游戏重新分配空闲弓箭手（守墙排队的主要路径，夜袭开始时触发）后立即取消排队。
    /// DistributeArchers 只处理部分情形，实际分配守墙深度的是 DistributeFreeArchers。
    /// </summary>
    [HarmonyPatch(typeof(Kingdom), nameof(Kingdom.DistributeFreeArchers))]
    public static class WallQueueFreeArcherDistributionPatch
    {
        public static void Postfix(Kingdom __instance)
        {
            FeatureBehaviour.DisableWallQueueing(__instance);
        }
    }

    /// <summary>
    /// 骑士正在去拿取铁剑（盔甲掉落 _targetArmor 非空）的路上时，禁止“回城墙驻守”的判定成立。
    /// “回城墙”的目标站位由 rank 推导，状态机在行走途中会反复评估 ShouldGoToWall，
    /// 一旦成立就会中断 GrabArmor 协程、把骑士拉回墙边（改 rank 时尤其明显）。
    /// 这里在拿取动作完成（_targetArmor 被清空）之前一律返回 false，保证拿取铁剑的过程不被打断；
    /// 拿到铁剑后恢复原生判定。DisableWallQueueing 也会跳过这类骑士，不动它们的 rank。
    /// </summary>
    [HarmonyPatch(typeof(Knight), nameof(Knight.ShouldGoToWall))]
    public static class KnightKeepArmorGrabPatch
    {
        public static bool Prefix(Knight __instance, ref bool __result)
        {
            if (FeatureBehaviour.NativeBehaviorOnly) return true;
            try
            {
                if (__instance != null && __instance._targetArmor != null)
                {
                    __result = false;
                    return false;   // 跳过原生判定
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// 工人启用（读档恢复/新生成）后立即纠正驻守侧：原生 OnEnable 已先按城堡侧初始化，
    /// 只靠每 2 秒的周期检测会让工人在读档后先跑向旧驻守侧，直到夜间才回到改派侧。
    /// </summary>
    [HarmonyPatch(typeof(Worker), "OnEnable")]
    public static class WorkerStationSideOnEnablePatch
    {
        public static void Postfix(Worker __instance)
        {
            FeatureBehaviour.ApplyStationSideToWorker(__instance);
        }
    }

    /// <summary>
    /// 付费攻门前先挑出本次出动的骑士小队，供 CanCharge 过滤使用。
    /// 原版按哈希集遍历、只看弓箭手人数，顺序随机且不区分骑士等级。
    /// </summary>
    [HarmonyPatch(typeof(PayableBorder), nameof(PayableBorder.Pay))]
    public static class ChargeSquadPriorityPayPatch
    {
        public static void Prefix(PayableBorder __instance)
        {
            FeatureBehaviour.PrepareChargePick(__instance);
        }

        public static void Postfix()
        {
            FeatureBehaviour.FinishChargePick();
        }
    }

    /// <summary>
    /// PayableBorder.Pay 遍历骑士期间只放行选中的小队，
    /// 从而让原版循环选中"满员 → 高级骑士 → 更近"的那一支。
    /// </summary>
    [HarmonyPatch(typeof(Knight), nameof(Knight.CanCharge))]
    public static class ChargeSquadPriorityCanChargePatch
    {
        public static void Postfix(Knight __instance, ref bool __result)
        {
            if (!__result || __instance == null) return;
            if (!FeatureBehaviour.AllowChargeCandidate(__instance)) __result = false;
        }
    }

    /// <summary>
    /// 标记“本次摇铃付钱”流程：只有付钱触发的摇铃才弹选人窗口；
    /// 读档时 Boat.ApplyData 也会调用 OnBoatSummonBellRang 恢复乘客，那种情况必须直接放行。
    /// </summary>
    [HarmonyPatch(typeof(BoatSummoningBell), nameof(BoatSummoningBell.Pay))]
    public static class BoatSummoningBellPayPatch
    {
        public static void Prefix()
        {
            FeatureBehaviour._bellSummonFromPay = true;
        }

        public static void Postfix()
        {
            FeatureBehaviour._bellSummonFromPay = false;
        }
    }

    /// <summary>
    /// 摇铃后先弹出选人窗口，拦截本次原生召唤；玩家确认/取消后再由本模组主动调用原生方法。
    /// 这样船的 HasSummonedPassengers、各舰队船状态等副作用仍由原生逻辑完成。
    /// </summary>
    [HarmonyPatch(typeof(Boat), nameof(Boat.OnBoatSummonBellRang))]
    public static class BoatSummonBellSelectPatch
    {
        public static bool Prefix(Boat __instance)
        {
            if (FeatureBehaviour._bellAllowNativeSummon) return true;
            // 读取后立即消费标志：即使 Pay 内部抛异常导致 Postfix 未执行，也不会让标志悬挂到之后的
            // 读档恢复（Boat.ApplyData）调用上，避免读档时误弹选人窗口。
            bool fromPay = FeatureBehaviour._bellSummonFromPay;
            FeatureBehaviour._bellSummonFromPay = false;
            // 非付钱触发的调用（读档恢复乘客）不弹窗
            if (!fromPay) return true;
            if (__instance == null) return true;
            // 窗口显示成功则跳过原生召唤，等玩家确认后再调用
            return !FeatureBehaviour.BeginBellSelection(__instance);
        }
    }

    /// <summary>
    /// 工人动态避怪：动态避怪距离内有敌人时强制 Flee；有工作的工人暂停工作（只在 ResetWorkState(true)
    /// 里把 _currentWork 挪到 _queuedWork，不取消工作位占用），跑回本侧驻守点；该侧敌人清零后从队列恢复。
    /// 回城驻守状态由 _shelterWorkers 统一维持，直到该侧进攻怪物清零。
    /// </summary>
    [HarmonyPatch(typeof(Worker), nameof(Worker.ShouldFlee))]
    public static class WorkerForceFleePatch
    {
        public static void Postfix(Worker __instance, ref bool __result)
        {
            if (__instance == null) return;
            // 洞窟流程中所有 NPC 行为交还游戏原生
            if (FeatureBehaviour.NativeBehaviorOnly) return;
            // 无敌人在场（绝大多数时间）：整段跳过。ShouldFlee 每帧对每个工人都要执行一次，
            // 这层早退能省掉下面全部互操作调用（驻守状态的清理由 UpdateShelterWorkers 每帧负责）。
            if (!FeatureBehaviour.HasDangerousEnemies) return;
            try
            {
                Kingdom kingdom = FeatureBehaviour.CachedKingdom;
                if (kingdom == null) return;
                if (!FeatureBehaviour.TryGetX(__instance, out float x)) return;

                // 已处于回城驻守：该侧还有进攻怪物就一直保持 Flee，
                // 期间绝不因为“已回到城墙内”而放行（那正是回墙后又向外跑的根因）。
                if (FeatureBehaviour.TryHandleShelterShouldFlee(__instance, kingdom, ref __result)) return;

                // 驻守侧用工人“当前所在侧”，保证回城点永远在本侧。
                // 不能用 _targetSide：它在换侧/驻守侧改派后可能与工人当前位置不一致，
                // 一旦按它算驻守点（或交给原生 Shelter），工人就会从这一侧一路跑到另一侧。
                // （侧别一次算好，既给避怪阈值用，也给后面的同侧判定用）
                Side side = FeatureBehaviour.AttackSideFromX(kingdom, x);
                bool enemiesOnSide = FeatureBehaviour.HasEnemyOnSideOf(kingdom, side);

                // 只有本侧真有进攻怪物时才触发避怪。原实现用“全图最近敌人”判定，
                // 城墙较远时对侧敌人也会落进阈值；原生 Flee 的落点按 _targetSide 计算，
                // 驻守侧被改派后就会把整侧工人带向另一侧。
                if (enemiesOnSide)
                {
                    float fleeRange = FeatureBehaviour.ComputeFleeRange(kingdom, x, side);
                    FeatureBehaviour.ForceFleeIfThreatened(fleeRange, x, ref __result);
                }

                // 回城波：同侧已有工人在回城，且自己与它同坐标或更靠外 → 立即也回城，
                // 保证回城队伍外侧不会还有人继续干活（不必等敌人进入自己的动态避怪距离）。
                bool joinShelter = enemiesOnSide && FeatureBehaviour.ShouldJoinShelter(__instance, side, x);

                if (enemiesOnSide && (__result || joinShelter))
                {
                    __result = true;
                    // 工作状态只在确实要进入驻守时读取：绝大多数工人不在回城判定内，
                    // 把两次互操作读取从每帧全员下移到少数命中者。
                    bool hasWork;
                    try { hasWork = __instance._currentWork != null || __instance._queuedWork != null; }
                    catch { hasWork = false; }
                    // 有工作就暂停工作；没工作也纳入统一驻守控制（避免原生 Flee 落点跑到另一侧）
                    FeatureBehaviour.EnsureShelter(__instance, kingdom, side, x, hasWork);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// 暂停工作避怪时接管 Worker.ResetWorkState(true)：原生实现会调用 Workable.CancelWork(worker)
    /// 释放工作位占用，再调用 Kingdom.ReassignWork 重新派活，结果就是“工作被撤掉、可能被别的工人接走”。
    /// 这里改为把 _currentWork 原样挪进 _queuedWork，保留工作位归属，等怪物清零后从队列继续。
    /// </summary>
    [HarmonyPatch(typeof(Worker), "ResetWorkState")]
    public static class WorkerPauseResetWorkStatePatch
    {
        public static bool Prefix(Worker __instance, bool keepWork)
        {
            if (FeatureBehaviour.NativeBehaviorOnly) return true;
            return !FeatureBehaviour.TryPauseResetWorkState(__instance, keepWork);
        }
    }

    /// <summary>
    /// 回城驻守期间让 Worker.IsAvailable 返回 false：
    /// 有工作的工人 _currentWork 已被挪进 _queuedWork，而原生 IsAvailable 只看 _currentWork；
    /// 不拦的话 Kingdom.ReassignWork 可能把它当空闲工人、用新工作覆盖掉暂停中的工作。
    /// </summary>
    [HarmonyPatch(typeof(Worker), nameof(Worker.IsAvailable))]
    public static class WorkerPausedUnavailablePatch
    {
        public static void Postfix(Worker __instance, ref bool __result)
        {
            if (FeatureBehaviour.NativeBehaviorOnly) return;
            if (__result && FeatureBehaviour.IsShelterWorker(__instance)) __result = false;
        }
    }

    /// <summary>
    /// 回城驻守的工人一旦跑进该侧城墙内侧，就把状态机选择结果改成游戏原生 Shelter(1)，
    /// 由游戏自己完成“驻守”的站位（和原生一样蹲在城墙内侧），MOD 不再逐帧接管移动，避免在墙边来回跑。
    /// 仅当工人的 _targetSide 与当前所在侧一致、且该侧有已完成城墙时才改写，避免原生落点把工人带去另一侧。
    /// 注意：目标方法位于编译器生成的闭包类（Worker/__c__DisplayClassXXX_0）里，闭包编号会随游戏更新变化，
    /// 因此不再硬编码类型名，改为运行时在 Worker 的嵌套类型中按方法签名动态定位后打补丁。
    /// </summary>
    public static class WorkerPausedNativeShelterPatch
    {
        private static PropertyInfo _thisProperty;
        private static bool _applied;

        /// <summary>在 Plugin.Load 中调用：动态定位 Worker 行为闭包方法并挂上 Postfix。</summary>
        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            try
            {
                MethodInfo target = null;
                foreach (Type nested in typeof(Worker).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    MethodInfo method = nested.GetMethod("_Behaviour_b__0",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (method == null || method.ReturnType != typeof(int) || method.GetParameters().Length != 0) continue;
                    PropertyInfo self = nested.GetProperty("__4__this",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (self == null || !typeof(Worker).IsAssignableFrom(self.PropertyType)) continue;
                    target = method;
                    _thisProperty = self;
                    break;
                }
                if (target == null)
                {
                    ModPerf.Note("未找到 Worker 行为闭包方法 _Behaviour_b__0，回城驻守 Shelter 接管本次不生效");
                    return;
                }
                MethodInfo postfix = typeof(WorkerPausedNativeShelterPatch).GetMethod(nameof(Postfix),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                _applied = true;
            }
            catch (Exception e)
            {
                ModPerf.Note("Worker 行为闭包补丁挂载失败（" + e.GetType().Name + "：" + e.Message + "）");
            }
        }

        public static void Postfix(object __instance, ref int __result)
        {
            if (FeatureBehaviour.NativeBehaviorOnly || __instance == null || _thisProperty == null) return;
            try
            {
                Worker worker = _thisProperty.GetValue(__instance) as Worker;
                if (worker == null) return;
                FeatureBehaviour.TryOverrideShelterBehaviour(worker, ref __result);
            }
            catch { }
        }
    }

    /// <summary>
    /// 弓箭手避怪强制补丁：与 Worker 同理——原生 ShouldFlee 实时读 fleeRange，但 Scanner 探测半径固定
    /// （前向常量 6、后向 = 生成时的 shootRange），超出探测范围就看不见敌人。按模组缓存的危险敌人表 +
    /// ComputeFleeRange 动态阈值强制返回 true；fleeRange 字段保持原值（它还参与落点计算）。
    /// 避怪粘滞与工人一致：该侧有进攻怪物时一旦触发过避怪就记入 _stickyFleeArchers，怪物清零前
    /// ShouldFlee 恒真；粘滞只对城墙外弓箭手生效，回到城墙内后解除、退化为原生驻守行为。
    /// </summary>
    [HarmonyPatch(typeof(Archer), nameof(Archer.ShouldFlee))]
    public static class ArcherForceFleePatch
    {
        public static void Postfix(Archer __instance, ref bool __result)
        {
            if (__instance == null) return;
            // 洞窟流程中所有 NPC 行为交还游戏原生
            if (FeatureBehaviour.NativeBehaviorOnly) return;
            // 无敌人在场：整段跳过（粘滞标记由 RefreshFleeEnemies 在敌人清零时统一清理）
            if (!FeatureBehaviour.HasDangerousEnemies) return;
            try
            {
                // 小队弓箭手（随骑士出战的弓兵/编队单位）不参与动态避怪，保持原版跟随骑士的行为；
                // 骑士本身是独立类型、没有 ShouldFlee，这里也一并排除“有骑士/编队”的弓箭手。
                try
                {
                    if (__instance.isKnightSoldier || __instance._knight != null || __instance._currentFormation != null)
                    {
                        FeatureBehaviour._stickyFleeArchers.Remove(__instance.GetInstanceID());
                        return;
                    }
                }
                catch { }

                int id = __instance.GetInstanceID();

                // 已在守卫槽（箭塔或城墙）上的弓箭手行为完全交还游戏原生：它们本来就在岗位射击，
                // MOD 再强制 Flee 会让整侧守军离开岗位；原生 Flee 落点按驻守侧计算，
                // 驻守侧被改派后就会出现“整侧弓箭手一起跑向另一侧”。
                bool inGuardSlot;
                try { inGuardSlot = __instance.inGuardSlot || __instance._guardSlot != null; }
                catch { inGuardSlot = false; }
                if (inGuardSlot)
                {
                    FeatureBehaviour._stickyFleeArchers.Remove(id);
                    return;
                }

                if (!FeatureBehaviour.TryGetX(__instance, out float x)) return;
                Kingdom kingdom = FeatureBehaviour.CachedKingdom;
                if (kingdom == null) return;

                // 只对本侧有敌人的弓箭手触发避怪：对侧敌人再近也不应把这一侧的守军带走
                if (!FeatureBehaviour.HasEnemyOnSide(kingdom, x))
                {
                    FeatureBehaviour._stickyFleeArchers.Remove(id);
                    return;
                }

                float fleeRange = FeatureBehaviour.ComputeFleeRange(kingdom, x);
                FeatureBehaviour.ForceFleeIfThreatened(fleeRange, x, ref __result);

                // 避怪粘滞（与工人相同）：粘滞只对城墙外的弓箭手生效，
                // 回到城墙内（fleeRange=0）后解除粘滞，交还原生驻守行为。
                if (fleeRange > 0f)
                {
                    if (__result || FeatureBehaviour._stickyFleeArchers.Contains(id))
                    {
                        __result = true;
                        FeatureBehaviour._stickyFleeArchers.Add(id);
                    }
                }
                else
                {
                    FeatureBehaviour._stickyFleeArchers.Remove(id);   // 已回到城墙内：解除粘滞，交还原生行为
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// 税官每日利息上限：原版预制体 maxInterest=8，Banker 初始化时统一改写为 MOD 设定值。
    /// 只改上限，不改变每日 10% 的计息逻辑和复利方式。
    /// </summary>
    [HarmonyPatch(typeof(Banker), nameof(Banker.Awake))]
    public static class BankerInterestCapPatch
    {
        public static void Postfix(Banker __instance)
        {
            FeatureBehaviour.ApplyDailyInterestCap(__instance);
        }
    }

    /// <summary>
    /// 轻量性能监控：记录帧尖峰与各周期任务耗时，用于定位偶发卡顿。
    /// 仅当单帧 ≥40ms 时计数、≥100ms 时立即输出一条日志（限频），每 10 秒汇总一次；
    /// 日志附带游戏状态、菜单/洞窟/覆盖层、焦点、堆占用等上下文——卡顿不一定是 MOD 性能问题，
    /// 加载、暂停、失焦、原生 GC 等情况也能从日志一眼区分。
    /// </summary>
    internal static class ModPerf
    {
        private const float SpikeMs = 40f;          // 计入统计的尖峰阈值
        private const float BigSpikeMs = 100f;      // 立即记录的严重尖峰阈值
        private const float ImmediateCooldown = 2f; // 严重尖峰日志最短间隔
        private const float WindowSeconds = 10f;    // 统计汇总窗口
        private const float RecentTaskSeconds = 0.6f;

        private static readonly BepInEx.Logging.ManualLogSource Log =
            BepInEx.Logging.Logger.CreateLogSource("BetterKingdom.Perf");
        private struct TaskRecord { public float At; public float Ms; }
        private static readonly Dictionary<string, TaskRecord> _tasks = new Dictionary<string, TaskRecord>(32);
        private static readonly List<KeyValuePair<string, TaskRecord>> _recent = new List<KeyValuePair<string, TaskRecord>>(32);
        private static readonly System.Text.StringBuilder _sb = new System.Text.StringBuilder(512);
        private static readonly Comparison<KeyValuePair<string, TaskRecord>> TaskCompare =
            (a, b) => b.Value.Ms.CompareTo(a.Value.Ms);

        private static bool _started;
        private static float _windowStart, _lastImmediate;
        private static int _count40, _count60, _count100;
        private static int _frames, _count20, _count30;
        private static float _sumMs;
        private static float _maxMs;
        private static float _maxTaskMs;
        private static string _maxTask;
        private static float _maxTaskAt;

        internal static long Mark() => System.Diagnostics.Stopwatch.GetTimestamp();

        /// <summary>写一条诊断说明（不参与尖峰统计，仅用于初始化/模式切换等低频事件）。</summary>
        internal static void Note(string message)
        {
            try { Log.LogInfo("[Perf] " + message); } catch { }
        }

        internal static float End(string task, long mark)
        {
            try
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - mark) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                float now = Time.unscaledTime;
                _tasks[task] = new TaskRecord { At = now, Ms = (float)ms };
                if (ms > _maxTaskMs)
                {
                    _maxTaskMs = (float)ms;
                    _maxTask = task;
                    _maxTaskAt = now;
                }
                return (float)ms;
            }
            catch { return 0f; }
        }

        internal static void Tick(float dtMs)
        {
            try
            {
                float now = Time.unscaledTime;
                if (!_started)
                {
                    _started = true;
                    _windowStart = now;
                    _lastImmediate = -100f;
                    Log.LogInfo("性能监控已启动：单帧>=40ms 计入统计，>=100ms 立即记录；每 10 秒汇总一次。");
                }

                if (dtMs >= SpikeMs)
                {
                    _count40++;
                    if (dtMs >= 60f) _count60++;
                    if (dtMs >= BigSpikeMs) _count100++;
                    if (dtMs > _maxMs) _maxMs = dtMs;
                }
                // 20/30ms 档位与平均帧时间：用来区分“持续低帧率”和“偶发整堆 GC 尖峰”
                _frames++;
                _sumMs += dtMs;
                if (dtMs >= 20f) _count20++;
                if (dtMs >= 30f) _count30++;

                if (dtMs >= BigSpikeMs && now - _lastImmediate >= ImmediateCooldown)
                {
                    _lastImmediate = now;
                    _sb.Clear();
                    _sb.Append("[Perf] 帧尖峰 ").Append(dtMs.ToString("0.0")).Append("ms");
                    AppendContext();
                    _sb.Append(" 近期任务=");
                    AppendRecentTasks(now, RecentTaskSeconds);
                    Log.LogWarning(_sb.ToString());
                }

                if (now - _windowStart < WindowSeconds) return;
                // 有 40ms 尖峰、20ms 档位超过 10 帧、或平均帧时间偏高时都写一条，便于识别持续卡顿
                if (_count40 > 0 || _count20 >= 10 || (_frames > 0 && _sumMs / _frames >= 16f))
                {
                    _sb.Clear();
                    _sb.Append("[Perf] 最近").Append((now - _windowStart).ToString("0")).Append("秒：>=40ms ")
                        .Append(_count40).Append(" 次，>=60ms ").Append(_count60).Append(" 次，>=100ms ")
                        .Append(_count100).Append(" 次，最大 ").Append(_maxMs.ToString("0.0")).Append("ms");
                    if (_frames > 0)
                    {
                        float avg = _sumMs / _frames;
                        _sb.Append("，平均 ").Append(avg.ToString("0.00")).Append("ms(≈")
                            .Append((1000f / Mathf.Max(0.01f, avg)).ToString("0")).Append("FPS)")
                            .Append("，>=20ms ").Append(_count20).Append(" 次，>=30ms ").Append(_count30).Append(" 次");
                    }
                    if (!string.IsNullOrEmpty(_maxTask) && now - _maxTaskAt <= WindowSeconds)
                        _sb.Append("，最慢任务 ").Append(_maxTask).Append(" ").Append(_maxTaskMs.ToString("0.00")).Append("ms");
                    AppendContext();
                    Log.LogInfo(_sb.ToString());
                }
                _windowStart = now;
                _count40 = _count60 = _count100 = 0;
                _count20 = _count30 = 0;
                _frames = 0;
                _sumMs = 0f;
                _maxMs = 0f;
                _maxTaskMs = 0f;
                _maxTask = null;
            }
            catch { }
        }

        /// <summary>输出当前游戏/显示环境上下文（仅在写日志时调用，正常帧零分配）。</summary>
        private static void AppendContext()
        {
            try
            {
                Managers managers = SingletonMonoBehaviour<Managers>.Inst;
                Game game = managers != null ? managers.game : null;
                _sb.Append(" 游戏状态=").Append(game != null ? game.state.ToString() : "无");
                Kingdom kingdom = managers != null ? managers.kingdom : null;
                if (kingdom != null)
                {
                    try { _sb.Append(" 敌人=").Append(managers.enemies != null ? managers.enemies.AllEnemies.Count : 0); } catch { }
                    try { _sb.Append(" 人口=").Append(kingdom._characters != null ? kingdom._characters.Count : 0); } catch { }
                }
                CaveHelper cave = managers != null ? managers.caveHelper : null;
                if (cave != null)
                {
                    try { if (cave.InCaveSequence) _sb.Append(" 洞窟流程=是"); } catch { }
                }
            }
            catch { }
            try { _sb.Append(" 设置窗=").Append(ModWindowBehaviour.IsOpen); } catch { }
            try { _sb.Append(" 覆盖层=").Append(MapOverlayBehaviour.IsOverlayVisibleNow); } catch { }
            try { _sb.Append(" 焦点=").Append(Application.isFocused); } catch { }
            try { _sb.Append(" timeScale=").Append(Time.timeScale.ToString("0.##")); } catch { }
            try { _sb.Append(" 堆=").Append(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / (1024 * 1024)).Append("MB"); } catch { }
            try { _sb.Append(" GCMode=").Append(UnityEngine.Scripting.GarbageCollector.GCMode.ToString()); } catch { }
        }

        /// <summary>列出最近执行过的 MOD 周期任务及耗时（尖峰发生在这些任务附近时可快速定位）。</summary>
        private static void AppendRecentTasks(float now, float seconds)
        {
            _recent.Clear();
            float since = now - seconds;
            foreach (var kv in _tasks)
                if (kv.Value.At >= since) _recent.Add(kv);
            if (_recent.Count == 0) { _sb.Append("无"); return; }
            _recent.Sort(TaskCompare);
            int count = Math.Min(6, _recent.Count);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) _sb.Append('、');
                _sb.Append(_recent[i].Key).Append(' ').Append(_recent[i].Value.Ms.ToString("0.00"))
                    .Append("ms(").Append(((now - _recent[i].Value.At) * 1000f).ToString("0")).Append("ms前)");
            }
        }
    }
}
