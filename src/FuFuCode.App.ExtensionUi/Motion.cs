using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;

namespace FuFuCode.App.Views;

/// <summary>
/// 全应用唯一的动效引擎。规范见 docs/design/motion-system.md。
///
/// 时长四档（Windows 11 / WinUI 节奏）：<see cref="Fast"/> 83ms 反馈、<see cref="Base"/> 167ms 组件、
/// <see cref="Slow"/> 250ms 区域、<see cref="Long"/> 333ms 页面与大位移；位移距离不同时用 <see cref="ForDistance"/>。
/// 曲线三条：<see cref="Decelerate"/> 进入、<see cref="Accelerate"/> 退出、<see cref="PointToPoint"/> 同屏移动；
/// 颜色与透明度反馈用线性。会被打断或需要保留速度的运动用 <see cref="SpringValue"/>。
///
/// 全部动画走窗口的动画帧（与屏幕刷新对齐），同一对象的新目标总是从当前值和当前速度继续，
/// 旧回调不会覆盖新状态。系统关闭“动画效果”或低内存档关闭视效时（<see cref="Reduced"/>）一律直接落到终态。
/// </summary>
public static class Motion
{
    // ── 时长令牌 ─────────────────────────────────────────────

    /// <summary>83ms：悬停、按下、选中等即时反馈（WinUI ControlFasterAnimationDuration）。</summary>
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(83);

    /// <summary>167ms：组件级出现/消失、展开收起、浮层、指示条（WinUI ControlFastAnimationDuration）。</summary>
    public static readonly TimeSpan Base = TimeSpan.FromMilliseconds(167);

    /// <summary>250ms：停靠区、面板、对话框等区域级过渡（WinUI ControlNormalAnimationDuration）。</summary>
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(250);

    /// <summary>333ms：页面切换与跨越大半屏的位移。</summary>
    public static readonly TimeSpan Long = TimeSpan.FromMilliseconds(333);

    /// <summary>[兼容名] 旧微交互时长 → <see cref="Fast"/>。</summary>
    public static readonly TimeSpan FastDuration = Fast;
    /// <summary>[兼容名] 旧常规过渡时长 → <see cref="Base"/>。</summary>
    public static readonly TimeSpan StandardDuration = Base;
    /// <summary>[兼容名] 旧大面积过渡时长 → <see cref="Slow"/>。</summary>
    public static readonly TimeSpan SlowDuration = Slow;
    /// <summary>[兼容名] 消息进入 → <see cref="Base"/>。</summary>
    public static readonly TimeSpan EnterDuration = Base;
    /// <summary>[兼容名] 底部元信息进入 → <see cref="Fast"/>。</summary>
    public static readonly TimeSpan FooterDuration = Fast;

    /// <summary>
    /// 按位移距离取时长：小位移快、大位移慢，但始终落在四档之内。
    /// ≤ 120px → Base，≤ 480px → Slow，更远 → Long。
    /// </summary>
    public static TimeSpan ForDistance(double pixels)
    {
        var distance = Math.Abs(pixels);
        return distance <= 120 ? Base : distance <= 480 ? Slow : Long;
    }

    /// <summary>列表依次进入的间隔：每项 20ms，最多前 6 项错开，总错开不超过 100ms。</summary>
    public static TimeSpan Stagger(int index) => TimeSpan.FromMilliseconds(Math.Clamp(index, 0, 5) * 20);

    // ── 曲线令牌 ─────────────────────────────────────────────

    /// <summary>进入、展开、出现：快出慢收（Windows Fast Out Slow In，cubic-bezier(0,0,0,1)）。</summary>
    public static readonly Easing Decelerate = new SplineEasing(0, 0, 0, 1);

    /// <summary>退出、收起、消失：慢起快走（Windows Slow Out Fast In，cubic-bezier(1,0,1,1)）。</summary>
    public static readonly Easing Accelerate = new SplineEasing(1, 0, 1, 1);

    /// <summary>同屏位置移动（指示条、滚动到某处）：cubic-bezier(0.55,0.55,0,1)。</summary>
    public static readonly Easing PointToPoint = new SplineEasing(0.55, 0.55, 0, 1);

    /// <summary>颜色与透明度的即时反馈。</summary>
    public static readonly Easing Linear = new LinearEasing();

    /// <summary>[兼容名] 旧唯一缓动 → <see cref="Decelerate"/>。</summary>
    public static Easing CubicEase => Decelerate;
    /// <summary>[兼容名] → <see cref="Decelerate"/>。</summary>
    public static Easing FluentEasing => Decelerate;

    // ── 环境 ─────────────────────────────────────────────────

    /// <summary>
    /// 是否直接落终态：系统关闭动画效果、低内存档关闭视效，或无头自测（断言只检查终态）。
    /// </summary>
    public static bool Reduced =>
        ExtensionHostEnvironment.Current.ReducedMotion || ExtensionHostEnvironment.Current.DisableVisualEffects;

    /// <summary>毫秒时钟。测试可替换为可控时钟，按帧推进验证中途打断与收敛。</summary>
    internal static Func<double> NowMs { get; set; } = () => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    /// <summary>测试用帧调度：设置后所有帧请求交给它排队，由测试配合 <see cref="NowMs"/> 逐帧推进。</summary>
    internal static Action<Action>? FrameSchedulerForTesting { get; set; }

    /// <summary>进入动画实际启动的次数，供原生回归判断某次操作是否触发了淡入。</summary>
    public static int AnimateInCountForTesting { get; private set; }

    /// <summary>
    /// 请求下一帧。有窗口时走窗口动画帧（与刷新率对齐，不会被后台计时器饿死）；
    /// 尚未挂到窗口时退回 16ms 渲染优先级计时器。
    /// </summary>
    public static void RequestFrame(TopLevel? owner, Action frame)
    {
        if (FrameSchedulerForTesting is { } scheduler)
        {
            scheduler(frame);
            return;
        }
        if (owner is not null)
        {
            owner.RequestAnimationFrame(_ => frame());
            return;
        }
        DispatcherTimer.RunOnce(frame, TimeSpan.FromMilliseconds(16), DispatcherPriority.Render);
    }

    // ── 补间 ─────────────────────────────────────────────────

    /// <summary>
    /// 把一个数值从 <paramref name="from"/> 补间到 <paramref name="to"/>，用于不能直接挂过渡的属性。
    /// 返回值 Dispose 即取消（不再回调 <paramref name="completed"/>）。默认曲线 <see cref="Decelerate"/>。
    /// </summary>
    public static IDisposable AnimateValue(double from, double to, TimeSpan duration,
        Action<double> apply, Action? completed = null, TopLevel? frameOwner = null, Easing? easing = null)
    {
        var tween = new Tween(from, to, duration, easing ?? Decelerate, apply, completed, frameOwner);
        tween.Start();
        return tween;
    }

    private sealed class Tween(double from, double to, TimeSpan duration, Easing easing,
        Action<double> apply, Action? completed, TopLevel? owner) : IDisposable
    {
        private double _startedAt;
        private bool _cancelled;

        public void Start()
        {
            if (Reduced || duration <= TimeSpan.Zero || Math.Abs(to - from) < 0.0001)
            {
                apply(to);
                completed?.Invoke();
                return;
            }
            _startedAt = NowMs();
            apply(from);
            RequestFrame(owner, Frame);
        }

        private void Frame()
        {
            if (_cancelled) return;
            if (Reduced)
            {
                Finish();
                return;
            }
            var progress = Math.Clamp((NowMs() - _startedAt) / duration.TotalMilliseconds, 0, 1);
            if (progress >= 1)
            {
                Finish();
                return;
            }
            apply(from + (to - from) * easing.Ease(progress));
            RequestFrame(owner, Frame);
        }

        private void Finish()
        {
            _cancelled = true;
            apply(to);
            completed?.Invoke();
        }

        public void Dispose() => _cancelled = true;
    }

    // ── 出现与消失（同一对象单一状态机，可中途反向）────────────

    private static readonly ConditionalWeakTable<Control, Presence> Presences = new();

    private static Presence PresenceOf(Control control) => Presences.GetValue(control, c => new Presence(c));

    /// <summary>淡入并从下方 <paramref name="offsetY"/> 移入。重复调用从当前进度继续，不会闪回透明。</summary>
    public static void AnimateIn(Control control, double offsetY = 6, TimeSpan? duration = null)
    {
        if (!Reduced) AnimateInCountForTesting++;
        PresenceOf(control).Move(1, offsetY, duration ?? EnterDuration, Decelerate, restart: true, completed: null);
    }

    /// <summary>底部卡进入：淡入，位移更小。</summary>
    public static void AnimateFooter(Control control) => AnimateIn(control, offsetY: 4, FooterDuration);

    /// <summary>淡出并下移 <paramref name="offsetY"/>；完成后回调。被新的进入打断时不回调。</summary>
    public static void AnimateOut(Control control, double offsetY = 4, Action? onCompleted = null) =>
        PresenceOf(control).Move(0, offsetY, Fast, Accelerate, restart: false, completed: onCompleted);

    /// <summary>
    /// 显示/隐藏原本用 IsVisible 硬切的元素。隐藏在动画结束后才撤掉可见性；
    /// 隐藏途中再次显示会从当前透明度反向，而不是被迟到的隐藏回调吞掉。
    /// </summary>
    public static void SetVisible(Control control, bool visible, double offsetY = 4)
    {
        var presence = PresenceOf(control);
        if (visible)
        {
            if (control.IsVisible && presence.Target >= 1) return;
            var fromHidden = !control.IsVisible;
            control.IsVisible = true;
            presence.Move(1, offsetY, Base, Decelerate, restart: fromHidden, completed: null);
            return;
        }
        if (!control.IsVisible) return;
        presence.Move(0, offsetY, Fast, Accelerate, restart: false, completed: () =>
        {
            control.IsVisible = false;
            // 隐藏后恢复不透明：其它代码若直接 IsVisible=true，不会显示成全透明。下次 SetVisible 会从 0 重新淡入。
            control.Opacity = 1;
        });
    }

    private sealed class Presence
    {
        private readonly Control _control;
        private TranslateTransform? _offset;
        private IDisposable? _animation;
        private int _generation;
        private double _progress = 1;
        private double _offsetY;

        public Presence(Control control) => _control = control;

        public double Target { get; private set; } = 1;

        public void Move(double target, double offsetY, TimeSpan duration, Easing easing, bool restart, Action? completed)
        {
            _animation?.Dispose();
            _animation = null;
            var generation = ++_generation;
            Target = target;
            _offsetY = offsetY;
            EnsureTransform();
            if (restart) _progress = 0;
            if (Reduced)
            {
                Apply(target);
                ClearTransformIfIdle();
                completed?.Invoke();
                return;
            }
            // 从当前进度继续：剩余距离越短，用时越短，避免反向时整段重播。
            var remaining = Math.Abs(target - _progress);
            var time = TimeSpan.FromMilliseconds(duration.TotalMilliseconds * Math.Max(remaining, .35));
            _animation = AnimateValue(_progress, target, time, Apply, () =>
            {
                if (generation != _generation) return;
                _animation = null;
                ClearTransformIfIdle();
                completed?.Invoke();
            }, TopLevel.GetTopLevel(_control), easing);
        }

        private void Apply(double progress)
        {
            _progress = progress;
            _control.Opacity = progress;
            if (_offset is not null) _offset.Y = _offsetY * (1 - progress);
        }

        /// <summary>只追加自己的位移，不覆盖控件原有的变换或过渡。</summary>
        private void EnsureTransform()
        {
            if (_offset is not null && ReferenceEquals(_control.RenderTransform, _offset)) return;
            if (_offset is not null && _control.RenderTransform is TransformGroup group && group.Children.Contains(_offset)) return;
            _offset = new TranslateTransform();
            switch (_control.RenderTransform)
            {
                case null:
                    _control.RenderTransform = _offset;
                    break;
                case Transform existing:
                    _control.RenderTransform = new TransformGroup { Children = { existing, _offset } };
                    break;
                default:
                    // 样式里的 TransformOperations（如按下缩放）不能并入 TransformGroup：只做淡入淡出，不抢变换。
                    _offset = null;
                    break;
            }
        }

        private void ClearTransformIfIdle()
        {
            if (_offset is null || Target < 1) return;
            _offset.Y = 0;
        }
    }

    // ── 弹簧 ─────────────────────────────────────────────────

    /// <summary>
    /// 弹簧参数（Apple 口径）：<see cref="Response"/> 为无阻尼时一个周期的秒数，越小越快；
    /// <see cref="DampingRatio"/> 1 为临界阻尼（不过冲），小于 1 会过冲回弹。
    /// </summary>
    public readonly record struct SpringSpec(double Response, double DampingRatio)
    {
        /// <summary>跟随类：滚动跟随最新输出、指示条、拖动后的吸附。约 200ms 内稳定，不过冲。</summary>
        public static readonly SpringSpec Follow = new(0.18, 1);

        /// <summary>组件级位置与尺寸变化。约 300ms 稳定，不过冲。</summary>
        public static readonly SpringSpec Standard = new(0.3, 1);

        /// <summary>面板与大块区域。约 450ms 稳定，不过冲。</summary>
        public static readonly SpringSpec Gentle = new(0.45, 1);

        /// <summary>直接操作释放（拖拽松手回位）。允许轻微过冲，只用于用户亲手拖动的对象。</summary>
        public static readonly SpringSpec Release = new(0.3, 0.85);

        internal double Stiffness => Math.Pow(2 * Math.PI / Response, 2);
        internal double Damping => 4 * Math.PI * DampingRatio / Response;
    }

    /// <summary>
    /// 可随时改目标的弹簧数值：改目标时保留当前位置与速度，运动连续、可打断。
    /// 适用于滚动跟随、指示条、尺寸跟随等“目标会在运动中变化”的场景。
    /// </summary>
    public sealed class SpringValue
    {
        private readonly Action<double> _apply;
        private readonly Func<TopLevel?> _owner;
        private readonly double _precision;
        private double _lastFrameAt;
        private bool _running;
        private int _generation;
        private Action? _settled;

        public SpringValue(double value, SpringSpec spec, Action<double> apply, Func<TopLevel?> owner, double precision = 0.5)
        {
            Value = Target = value;
            Spec = spec;
            _apply = apply;
            _owner = owner;
            _precision = precision;
        }

        public SpringSpec Spec { get; set; }
        public double Value { get; private set; }
        public double Velocity { get; private set; }
        public double Target { get; private set; }
        public bool IsAnimating => _running;

        /// <summary>设新目标；正在运动时保留速度继续。<paramref name="settled"/> 只在到达这个目标时回调。</summary>
        public void SetTarget(double target, Action? settled = null)
        {
            Target = target;
            _settled = settled;
            if (Reduced)
            {
                Snap(target);
                return;
            }
            if (_running) return;
            if (Math.Abs(target - Value) < _precision && Math.Abs(Velocity) < _precision * 10)
            {
                Snap(target);
                return;
            }
            _running = true;
            var generation = ++_generation;
            _lastFrameAt = NowMs();
            RequestFrame(_owner(), () => Frame(generation));
        }

        /// <summary>立即落到某值并停止（例如用户开始手动滚动）。</summary>
        public void Snap(double value)
        {
            Stop();
            Value = Target = value;
            Velocity = 0;
            _apply(value);
            var settled = _settled;
            _settled = null;
            settled?.Invoke();
        }

        /// <summary>停在当前位置，不再回调。</summary>
        public void Stop()
        {
            _generation++;
            _running = false;
            Velocity = 0;
        }

        /// <summary>外部改变了实际值（例如布局变化）时同步，不打断速度。</summary>
        public void Sync(double value) => Value = value;

        private void Frame(int generation)
        {
            if (generation != _generation) return;
            var now = NowMs();
            // 卡顿后不一次性跳过整段：最多按 64ms 推进，保持连续。
            var elapsed = Math.Clamp((now - _lastFrameAt) / 1000.0, 0, 0.064);
            _lastFrameAt = now;
            Step(elapsed);
            if (Math.Abs(Target - Value) < _precision && Math.Abs(Velocity) < _precision * 10)
            {
                _running = false;
                Value = Target;
                Velocity = 0;
                _apply(Value);
                var settled = _settled;
                _settled = null;
                settled?.Invoke();
                return;
            }
            _apply(Value);
            RequestFrame(_owner(), () => Frame(generation));
        }

        /// <summary>半隐式欧拉，1ms 子步：刚度高时也稳定。</summary>
        internal void Step(double seconds)
        {
            var k = Spec.Stiffness;
            var c = Spec.Damping;
            var steps = Math.Max(1, (int)Math.Ceiling(seconds / 0.001));
            var dt = seconds / steps;
            for (var i = 0; i < steps; i++)
            {
                var acceleration = -k * (Value - Target) - c * Velocity;
                Velocity += acceleration * dt;
                Value += Velocity * dt;
            }
        }
    }
}
