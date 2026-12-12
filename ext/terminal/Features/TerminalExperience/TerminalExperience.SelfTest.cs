using System.Runtime.CompilerServices;

// 终端体验单元测试入口（tests/FuFuCode.Extensions.Tests）需要访问终端输入接收端的
// 测试接缝（剪贴板替身、焦点/字符捕获钩子）。
[assembly: InternalsVisibleTo("FuFuCode.Extensions.Tests")]
