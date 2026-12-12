using System.Runtime.CompilerServices;

// 定向测试使用宿主内部接缝（例如设置与终端测试注入点）。
// 扩展只经 FuFuCode.App.ExtensionUi 契约访问宿主，不再编译期引用 FuFuCode.App，也不保留旧版类型转发相容层。
[assembly: InternalsVisibleTo("FuFuCode.App.Tests")]
[assembly: InternalsVisibleTo("FuFuCode.Extensions.Tests")]
