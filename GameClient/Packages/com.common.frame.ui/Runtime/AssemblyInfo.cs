using System.Runtime.CompilerServices;

// 把内部可见性开放给测试程序集。
// 该包里有大量「对框架有意义、对业务无意义」的协作类型（UIInstanceCache、UGUIViewHost、各类 Lease 等），
// 若为了可测性把它们统统改成 public，业务方就能绕过 UIService 直接操作缓存与宿主，
// 体系的层级约束会立刻失效；只对 Frame.Tests 开放才能在保持 API 收敛的前提下写细粒度断言。
[assembly: InternalsVisibleTo("Frame.Tests")]
