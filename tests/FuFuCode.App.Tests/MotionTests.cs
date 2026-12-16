using System;
using Avalonia.Controls;
using Avalonia.Media;
using FuFuCode.App.Views;

namespace FuFuCode.App.Tests;

/// <summary>
/// 动效引擎的设计承诺（docs/design/motion-system.md）：
/// 时长只落在令牌档位、弹簧临界阻尼不过冲、改目标保留速度、出现/消失可中途反向、
/// 不覆盖控件原有变换、系统关闭动画时直接落终态。判据来自规范条目，不依赖具体实现细节。
/// </summary>
internal static class MotionTests
{
    public static void Run(Checks checks)
    {
        // ── 令牌（规范 §2）──
        checks.Check(Motion.ForDistance(40) == Motion.Base && Motion.ForDistance(300) == Motion.Slow &&
                     Motion.ForDistance(-2000) == Motion.Long,
            "MOTION：按距离取时长只落在 Base/Slow/Long 三档，与方向无关");
        checks.Check(Motion.Stagger(0) == TimeSpan.Zero && Motion.Stagger(50) <= TimeSpan.FromMilliseconds(100),
            "MOTION：列表错开总量封顶 100ms，长列表不会越排越慢");

        // ── 弹簧数学（规范 §4）──
        var critical = new Motion.SpringValue(0, Motion.SpringSpec.Standard, _ => { }, () => null);
        var peak = 0d;
        SetTarget(critical, 100);
        for (var t = 0; t < 1000; t += 8)
        {
            critical.Step(0.008);
            peak = Math.Max(peak, critical.Value);
        }
        checks.Check(Math.Abs(critical.Value - 100) < 0.5 && peak <= 100.5,
            $"MOTION：临界阻尼弹簧 1s 内收敛且不过冲（终值={critical.Value:F2}, 峰值={peak:F2}）");

        var release = new Motion.SpringValue(0, Motion.SpringSpec.Release, _ => { }, () => null);
        var releasePeak = 0d;
        SetTarget(release, 100);
        for (var t = 0; t < 1000; t += 8)
        {
            release.Step(0.008);
            releasePeak = Math.Max(releasePeak, release.Value);
        }
        checks.Check(releasePeak > 100.5 && Math.Abs(release.Value - 100) < 1,
            $"MOTION：Release 弹簧（只用于拖拽松手）允许轻微过冲后回到目标（峰值={releasePeak:F2}）");

        var follow = new Motion.SpringValue(0, Motion.SpringSpec.Follow, _ => { }, () => null);
        SetTarget(follow, 100);
        for (var t = 0; t < 60; t += 8) follow.Step(0.008);
        var before = (follow.Value, follow.Velocity);
        SetTarget(follow, 300);
        follow.Step(0.008);
        checks.Check(before.Velocity > 0 && follow.Velocity > before.Velocity * .5 && follow.Value > before.Value,
            $"MOTION：运动中改目标保留当前位置与速度继续（前 v={before.Velocity:F0}, 后 v={follow.Velocity:F0}）");

        // ── 实时帧：需要动画开启 ──
        var previousSelfTest = FuFuCode.App.Program.SelfTestMode;
        var previousNative = FuFuCode.App.Program.NativeMotionSelfTest;
        FuFuCode.App.Program.SelfTestMode = true;
        FuFuCode.App.Program.NativeMotionSelfTest = true;
        try
        {
            if (Motion.Reduced)
            {
                Console.WriteLine("SKIP MOTION 实时帧用例：本机系统已关闭“动画效果”，引擎按规范直接落终态");
            }
            else
            {
                RunLive(checks);
            }
        }
        finally
        {
            FuFuCode.App.Program.SelfTestMode = previousSelfTest;
            FuFuCode.App.Program.NativeMotionSelfTest = previousNative;
        }

        // ── 关闭动画：直接落终态（规范 §7）──
        FuFuCode.App.Program.SelfTestMode = true;
        FuFuCode.App.Program.NativeMotionSelfTest = false;
        try
        {
            var applied = double.NaN;
            var completed = false;
            Motion.AnimateValue(0, 42, Motion.Long, v => applied = v, () => completed = true);
            checks.Check(applied == 42 && completed, "MOTION：动画关闭时补间同步落到终值并回调完成");
            var hidden = new Border { IsVisible = false };
            Motion.SetVisible(hidden, true);
            checks.Check(hidden.IsVisible && hidden.Opacity == 1, "MOTION：动画关闭时显示即刻完全不透明");
        }
        finally
        {
            FuFuCode.App.Program.SelfTestMode = previousSelfTest;
            FuFuCode.App.Program.NativeMotionSelfTest = previousNative;
        }
    }

    /// <summary>
    /// 确定性帧时钟：接管引擎的帧调度与毫秒时钟，每帧推进 16ms。
    /// 不依赖无头平台的渲染计时器，判据只看引擎在给定时间内的行为。
    /// </summary>
    private sealed class FrameClock : IDisposable
    {
        private readonly System.Collections.Generic.List<Action> _queue = new();
        private readonly Func<double> _previousNow = Motion.NowMs;
        private double _now = 1_000;

        public FrameClock()
        {
            Motion.NowMs = () => _now;
            Motion.FrameSchedulerForTesting = _queue.Add;
        }

        public bool Run(Func<bool> condition, int maxMs = 2000)
        {
            for (var elapsed = 0; elapsed <= maxMs; elapsed += 16)
            {
                if (condition()) return true;
                _now += 16;
                var frames = _queue.ToArray();
                _queue.Clear();
                foreach (var frame in frames) frame();
            }
            return condition();
        }

        public void Dispose()
        {
            Motion.FrameSchedulerForTesting = null;
            Motion.NowMs = _previousNow;
        }
    }

    private static void RunLive(Checks checks)
    {
        using var clock = new FrameClock();

        // 补间取消后不再回调完成。
        var cancelledCompleted = false;
        var tween = Motion.AnimateValue(0, 1, Motion.Slow, _ => { }, () => cancelledCompleted = true);
        clock.Run(() => false, 48);
        tween.Dispose();
        clock.Run(() => false, 400);
        checks.Check(!cancelledCompleted, "MOTION：补间被取消后不会再触发完成回调");

        // 时长令牌真实生效：Base 档 167ms 内完成，不会提前也不会拖到下一档。
        var finishedAt = -1;
        var elapsedMs = 0;
        Motion.AnimateValue(0, 1, Motion.Base, _ => { }, () => finishedAt = elapsedMs);
        clock.Run(() => { elapsedMs += 16; return finishedAt >= 0; }, 600);
        checks.Check(finishedAt is >= 160 and <= 200, $"MOTION：Base 补间按 167ms 档完成（实测 ≈{finishedAt}ms）");

        // 隐藏途中再次显示：不能被迟到的隐藏回调吞掉（旧实现的竞态）。
        var notice = new Border { IsVisible = false, Height = 20 };
        Motion.SetVisible(notice, true);
        var shown = clock.Run(() => notice.Opacity >= 1);
        Motion.SetVisible(notice, false);
        clock.Run(() => notice.Opacity < .9, 500);
        var midHide = notice.Opacity;
        Motion.SetVisible(notice, true);
        clock.Run(() => notice.Opacity >= 1);
        clock.Run(() => false, 400);
        checks.Check(shown && midHide < 1 && notice.IsVisible && notice.Opacity >= 1,
            $"MOTION：淡出途中再显示会反向回到可见，不被旧回调隐藏（中途={midHide:F2}, visible={notice.IsVisible}, opacity={notice.Opacity:F2}）");

        Motion.SetVisible(notice, false);
        clock.Run(() => !notice.IsVisible);
        checks.Check(!notice.IsVisible && notice.Opacity == 1,
            "MOTION：隐藏完成后撤掉可见性并恢复不透明，直接 IsVisible=true 也不会是全透明");

        // 不覆盖控件原有变换与过渡。
        var rotate = new RotateTransform(5);
        var transitions = new Avalonia.Animation.Transitions();
        var card = new Border { RenderTransform = rotate, Transitions = transitions, Height = 20 };
        Motion.AnimateIn(card);
        var entered = clock.Run(() => card.Opacity >= 1);
        var kept = card.RenderTransform is TransformGroup group && group.Children.Contains(rotate);
        checks.Check(entered && kept && ReferenceEquals(card.Transitions, transitions),
            "MOTION：进入动画只追加自己的位移，保留控件原有 RenderTransform 与 Transitions");

        // 弹簧实时运行：改目标后从当前位置继续，最终停在新目标。
        var values = new System.Collections.Generic.List<double>();
        var spring = new Motion.SpringValue(0, Motion.SpringSpec.Follow, values.Add, () => null);
        spring.SetTarget(100);
        clock.Run(() => spring.Value > 30);
        var mid = spring.Value;
        spring.SetTarget(200);
        var settled = clock.Run(() => !spring.IsAnimating, 3000);
        var monotonic = true;
        for (var i = 1; i < values.Count; i++) monotonic &= values[i] >= values[i - 1] - .01;
        checks.Check(settled && Math.Abs(spring.Value - 200) < .01 && monotonic && mid > 0 && values.Count > 3,
            $"MOTION：弹簧中途改目标连续前进、不回退，停在新目标（帧数={values.Count}）");
    }

    private static void SetTarget(Motion.SpringValue spring, double target)
    {
        // 纯数学用例只推进 Step，不排帧：直接改目标字段。
        typeof(Motion.SpringValue).GetProperty(nameof(Motion.SpringValue.Target))!
            .SetValue(spring, target);
    }
}
