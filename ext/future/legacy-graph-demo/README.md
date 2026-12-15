# 终端画布原型封存

来源：`77d240b8` 的 `src/FuFuCode.Fui/GraphDemo/` 与 `tests/FuFuCode.Fui.Tests/GraphDemoTests.cs`。完整保留原型及其测试，仅作未来复用参考，不再编入 FUI、注册命令或改变现有 Labmen 页面。

- 画布核：`GraphDemoScreen.cs`（`CellGrid`、差分栅格）、`GraphDemoSurface.cs`（终端输出）、`GraphDemoRouter.cs`（正交路由）、`GraphDemoLayout.cs`（布局）、`GraphDemoCanvasView.cs`（画布与小地图）。
- 配套外壳：其余文件保留现场契约、样例、入口、操作、测量与截图。画布部分仍引用原型类型，不能直接当作独立包。复用时须先解开旧业务模型与 FUI 内部绘制类型的耦合。
