# OBSharp.Interop.NativeBindGenerator

OBSharp.Interop.NativeBindGenerator 是一个基于 libclang 的命令行工具，可从 C 头文件中的函数和类型声明生成 C# P/Invoke 绑定。它也可以为 C++ 类生成 C 式导出包装，再为这些导出生成 C# 绑定。

生成的托管函数使用 .NET `LibraryImport`，支持根据声明生成调用约定、参数和返回值类型、结构体布局及不透明句柄。
生成的 `LibraryImport` 方法为 `internal`；完整的 C/C++ 声明会记录在生成代码的 XML 文档注释中。

## 环境要求

- .NET SDK 11（项目通过 [`global.json`](./global.json) 指定 SDK 版本）。
- 生成器解析头文件所需的 Clang 参数，例如包含目录、宏定义及语言标准。
- 使用 `cpp` / `qt` 子命令时，还需使用与目标 C++ 库相匹配的编译器和构建配置编译生成的 native 文件。
- 发布包按运行时标识（RID）分发：主包只包含工具清单，实际工具与 `libclang`、`libClangSharp` 原生库位于各 RID 子包中，安装时按当前平台自动选择，无需另行安装 Clang 或复制原生库。

## 安装与构建

本项目通过 GitHub Packages 发布 NuGet 工具包。首次安装前，先配置 OBSharp 的 GitHub Packages 源：

```powershell
dotnet nuget add source "https://nuget.pkg.github.com/OBSharp/index.json" `
  --name OBSharp `
  --username "<GitHub用户名>" `
  --password "<具有read:packages权限的PersonalAccessToken>" `
  --store-password-in-clear-text
```

GitHub Packages 使用 Personal Access Token (classic) 进行 NuGet 源认证。请妥善保管令牌，不要将其提交到仓库。配置源后安装全局工具：

```powershell
dotnet tool install --global OBSharp.Interop.NativeBindGenerator `
  --add-source "https://nuget.pkg.github.com/OBSharp/index.json"
```

如需安装指定版本，可追加 `--version <版本号>`。如果只想试用当前源码或尚未发布的版本，也可以在仓库根目录运行：

```powershell
dotnet run --project src/OBSharp.Interop.NativeBindGenerator -- --help
```

发布时需要同时推送主包和全部 RID 子包（`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-arm64`），否则安装时会缺少对应平台的原生库。

## 基本用法

工具按生成模式提供三个子命令，子命令必须是第一个参数：

```text
NativeBindGenerator <c|cpp|qt> [生成器选项] -- [clang 参数]
```

| 子命令 | 用途 |
| --- | --- |
| `c` | 直接解析 C 头文件生成 C# 绑定，不产出 native shim；`LibraryImport` 直接指向被绑定的库。 |
| `cpp` | 为 C++ 类生成 `extern "C"` 导出层，重新解析该导出层后再生成 C# 绑定。 |
| `qt` | 在 `cpp` 的基础上追加 Qt 特化（信号转连接导出、`QString` 走 UTF-8 借用、`QObject` 用 `deleteLater` 释放）。 |

`--header` 至少需要指定一个头文件，可以重复指定。分隔符 `--` 后的参数会原样传递给 libclang；头文件解析所需的 `-I`、`-D` 和 `-std` 等参数应放在分隔符之后。

### 从 C 头文件生成 C# 绑定

假设 `native_api.h` 声明了可供外部调用的 C 函数：

```c
typedef struct Widget Widget;

Widget* widget_create(void);
void widget_destroy(Widget* widget);
int widget_get_value(const Widget* widget);
```

运行生成器：

```powershell
NativeBindGenerator c `
  --header native_api.h `
  --namespace MyApp.Interop `
  --library-name mynative `
  --type-definition-output generated/types `
  --native-method-output generated/imports `
  --managed-method-output generated/wrap `
  --constant-output generated/constants `
  -- `
  -I/path/to/native/include `
  -std=c17
```

生成器会在四个输出目录下按阶段拆分文件（均是统一命名空间下的 partial 声明）：

- `<类型名>.g.d.cs`：阶段 1 的类型定义，每个结构体、联合体、枚举、`SafeHandle` 与定长数组 `InlineArray` 各一个文件。
- `<类型名>.g.n.<序号>.cs`：阶段 2 的 `LibraryImport` 原生导入声明。能按名称前缀与首参类型归类到某个类型的函数，其导入声明写入该类型的分片文件；无法归类的函数写入 `NativeMethods.g.n.<序号>.cs`。
- `<类型名>.g.<序号>.cs`：阶段 3 的托管封装（方法、属性与构造函数），按 `--methods-per-file` 分片。
- `<类型名>.g.c.<序号>.cs`：阶段 4 的常量。

`get_`/`set_` 成对的函数合并为属性；句柄类型的成员只有一次转发调用，因此生成表达式主体（`get => ...;`、`set => ...;`），只有 getter 时进一步简化为 `public int Value => Native_get_value(this);`。方法同样使用 `=>`。需要先通过 `fixed` 取得自身指针的结构体实例成员无法写成表达式主体，这类成员保留 `{ ... }` 块主体。

分散文件可让 Roslyn 并行解析并增量编译，避免单个巨大文件拖慢编译。将这些文件加入 C# 项目，并确保运行时能够加载 `--library-name` 指定的原生库。

#### 一个翻译单元里的多个库

`frontend/api/obs-frontend-api.h` 这类头文件会 `#include <obs.h>`，于是同一个翻译单元里同时存在两个库的导出。生成器解析的是**一个**翻译单元，默认会把这些声明全部当成待绑定目标，可在同一份源码上分两趟生成时用 `-isystem` 划出边界：

```powershell
# 第一趟：libobs。库自己的头文件用 -I
NativeBindGenerator c `
  --header libobs/obs.h `
  --namespace MyApp.OBS `
  --trim-prefix Obs `
  --library-name obs ...
  -- -x c -I include -I libobs

# 第二趟：前端 API。libobs 目录整棵改用 -isystem
NativeBindGenerator c `
  --header frontend/api/obs-frontend-api.h `
  --namespace MyApp.OBS.Frontend `
  --trim-prefix ObsFrontend `
  --exclude-system-headers `
  --external-trim-prefix Obs `
  --library-name obs-frontend-api ...
  -- -x c -I include -isystem libobs
```

开启 `--exclude-system-headers` 后，来自系统头的声明不再当作本库：

- **导出函数不收集**：第二趟只得到 `obs-frontend-api` 自己的 99 个符号，`libobs` 的 1450 个不会被误绑进前端命名空间。
- **类型只引用、不生成定义**：第二趟产物里不会出现 `Source`、`Scene`、`Darray` 这些类型的第二份定义，引用写成 `Source` 这样的简单名字，靠 C# 的外层命名空间解析到 `MyApp.OBS.Source`。
- **外部库的类型名用 `--external-trim-prefix` 计算**：两趟前缀往往不同（这里是 `Obs` 与 `ObsFrontend`），引用外部库时必须沿用另一趟的名字，否则会变成 `ObsScene` 而解析不到。

因此不需要「中和 `EXPORT` 的头文件副本」，也不需要比较两趟产物去重。注意第二趟依赖第一趟已经生成过被引用到的类型：如果某个类型只在第二趟出现，它会被当成导入类型引用出去，从而指向一个并不存在的类型。反过来，第一趟不要开这个开关（`-I` 传入的头文件本来就不算系统头，开着也不影响）。

#### 为 C++ 类生成包装和 C# 绑定

```powershell
NativeBindGenerator cpp `
  --header widget.hpp `
  --namespace MyApp.Interop `
  --library-name mynative `
  --native-output generated/native `
  --native-name widget_shim `
  --type-definition-output generated/types `
  --native-method-output generated/imports `
  --managed-method-output generated/wrap `
  --constant-output generated/constants `
  -- `
  -I/path/to/native/include `
  -std=c++20
```

此模式在 `--native-output` 目录下产出下列文件（所有 `*.cpp` 都位于该目录的根目录，文件名自带库序号）：

- `<native-name>.h`：导出头文件。开头先输出**统一的句柄前置声明块**（`typedef struct <句柄名> <句柄名>;`，按名字去重、覆盖参数与返回值里出现的全部句柄，含嵌套类型与模板实例），再按类输出注释化的句柄声明，最后是全部导出函数声明。由所有实现文件包含。
- `<native-name>.pch.h`：预编译头候选文件，只包含全部 `--header` 原始头文件；可直接交给 CMake 等构建系统生成 PCH。默认写绝对路径，开启 `--relative-includes` 后改写为相对 `--native-output` 的路径。
- `<native-name>.<序号>.cpp`（单库）或 `<native-name>.<库序号>.<源序号>.cpp`（多库）：导出函数的实现，按 `--max-exports-per-source` 切分。
- `<native-name>.cmake`：自包含的 CMake 清单，每个库一段 `add_library(...)` + `target_include_directories` + `OUTPUT_NAME`，并额外提供显式库列表变量（见下）。
- `cpp_shim_marshal.hpp`：C 侧的通用类型转换与内存管理工具（`qt` 子命令另产出 `qt_shim_marshal.hpp`）。
- `cpp_shim_libraries.txt`：每行「库名 + TAB + 导出符号」，供生成 C# 绑定时为每个函数写入正确的 `LibraryImport` 库名。

生成的 native 源码需要使用目标库对应的编译器、头文件、宏和链接设置构建成原生库。`--library-name` 应与最终加载的库名称相符。

> **固定名说明（P1-3）**：`cpp_shim_marshal.hpp`、`cpp_shim_libraries.txt`、`qt_shim_marshal.hpp` 三个文件名，以及导出宏 `CPP_SHIM_EXPORT` / `CPP_SHIM_CALL`，都是**固定名**，不随 `--native-name` 或 `--export-prefix` 变化；只有 `<native-name>` 系列与句柄前缀跟随参数。之所以保持固定，是因为它们以嵌入资源形式随工具分发、并与 Qt 侧已有的 CMake 配置兼容。

#### 单个库放不下时自动拆成多个库

一个 PE/COFF DLL 的导出表最多容纳 **65,535** 项，超过后链接器直接失败：

```text
LINK : fatal error LNK1189: 超过 65535 对象的库限制
```

导出数超过 `--max-exports-per-library`（默认 `65535`）时，生成器按容量贪心装箱把导出拆到多个库：

- **第一个库**沿用 `--native-name`（同时是 CMake 目标名）；
- **后续库**依次追加 `1`、`2`… 后缀；
- **所有** `.cpp` 都在 native 产物根目录，靠文件名里的库序号区分归属，因此不要用目录 GLOB 判断库归属；
- 生成的 C# 绑定里，每个 `LibraryImport` 指向真正包含该函数的那个库，调用方无需区分。

清单里会输出一个显式库列表变量，供下游直接接入：变量名为 `<目标名转大写、非字母数字字符替换为下划线>_LIBRARIES`。例如 `--native-name OBSharp.Interop.Qt.Native` 产出：

```cmake
# <native-name>.cmake 片段
set(OBSHARP_INTEROP_QT_NATIVE_LIBRARIES
    "OBSharp.Interop.Qt.Native"
    "OBSharp.Interop.Qt.Native1"
)
```

> 注意：目标名允许 `.`（如 `OBSharp.Interop.Qt.Native`），但列表变量名一律规范化成字母数字与下划线，避免带点号的变量名在 `${}` / `LISTS` 中与 CMake 组件语法混淆。
>
> 也可以直接遍历清单建立的目标，无需依赖列表变量：
>
> ```cmake
> get_directory_property(libraries BUILDSYSTEM_TARGETS)
> ```

完整片段：

```cmake
set(OBSHARP_INTEROP_QT_NATIVE_LIBRARIES
    "OBSharp.Interop.Qt.Native"
    "OBSharp.Interop.Qt.Native1"
)

set(CPP_SHIM_SOURCES_1
    "${CMAKE_CURRENT_LIST_DIR}/OBSharp.Interop.Qt.Native.1.1.cpp"
)
add_library(OBSharp.Interop.Qt.Native SHARED ${CPP_SHIM_SOURCES_1})
target_include_directories(OBSharp.Interop.Qt.Native PUBLIC "${CMAKE_CURRENT_LIST_DIR}")
target_compile_features(OBSharp.Interop.Qt.Native PUBLIC cxx_std_17)
set_target_properties(OBSharp.Interop.Qt.Native PROPERTIES OUTPUT_NAME "OBSharp.Interop.Qt.Native")
```

下游可这样消费：

```cmake
include("${OBSHARP_NATIVE_MANIFEST}")   # 指向 <native-name>.cmake

foreach(library IN LISTS OBSHARP_INTEROP_QT_NATIVE_LIBRARIES)
    target_compile_features(${library} PRIVATE cxx_std_20)
    target_compile_options(${library} PRIVATE /utf-8)
    target_link_libraries(${library} PRIVATE ${qt_targets})
endforeach()
```

> 注意：`<native-name>.cmake` 这个文件名与自包含形态是 alpha.7 起的变化，alpha.5 的 `generated-libraries.cmake`（变量式 `OBSHARP_NATIVE_LIBRARIES` + 每库 `_SOURCE_DIR`）**已被移除**，迁移时请改用上面的清单 + 库列表变量。

#### 符号到库名的清单格式

单个库容量够用时不需要关心它；一旦导出被拆成多个库，C# 绑定就必须知道**每个符号实际在哪个库里**，否则 `LibraryImport` 会指向错误的库、运行时抛 `EntryPointNotFoundException`。`cpp`/`qt` 自己产出的清单与手工编写的清单用的是同一种格式：

**每行 `<库名><TAB><符号>`，以 `#` 或 `//` 开头的行和空行被忽略。**

```text
# 导出符号 → 所属共享库；供 CBindingGenerator 生成 LibraryImport 库名。
# 每行：<库名><TAB><符号>

OBSharp.Interop.Qt.Native	cpp_shim_QAbstractAnimation_state
OBSharp.Interop.Qt.Native	cpp_shim_QAbstractAnimation_direction
obsharp-qt-shim.1	cpp_shim_QWidget_show
```

解析规则细节：

- **分隔符**：优先用**最后一个** TAB，因此库名自身即使含 TAB 也不会切错；没有 TAB 时才退化为**第一个**空格，此时库名不能含空格。含空格的库名请用 TAB 分隔。
- **字段顺序是库名在前、符号在后**，与文件头注释一致。
- **符号重复时后者覆盖前者**（同一符号出现在多行时，以最后一行为准）。
- **行尾**支持 LF 与 CRLF；UTF-8 编码，无需 BOM。
- 清单里**没有**记录的符号回退到 `--library-name`（`cpp`/`qt` 未显式给 `--library-manifest` 时会自动指向自己产出的那份清单）。
- 清单内容就是最终写入 `LibraryImport("...")` 的库名，因此应与原生库的**产物名**（如 `OBSharp.Interop.Qt.Native`、`obsharp-qt-shim`）一致，而不是 CMake 目标名——两者可能不同，见上文的输出名说明。

手写一份清单驱动跨库绑定：

```powershell
NativeBindGenerator c `
  --header all_exports.h `
  --library-name default_lib `
  --library-manifest symbols.txt `
  --type-definition-output generated/types `
  --native-method-output generated/imports `
  --managed-method-output generated/wrap `
  --constant-output generated/constants
```

`--library-manifest` 适用于 `c`、`cpp`、`qt` 三个子命令；`cpp`/`qt` 给出该选项时以它为准，未给出时使用按 `--library-manifest-output-name` 计算出的自带清单。

### Qt 支持

对 Qt 项目使用 `qt` 子命令：

```powershell
NativeBindGenerator qt `
  --header my_object.hpp `
  --library-name myqtbridge `
  -- `
  -I/path/to/qt/include `
  -std=c++20
```

该模式会对 Qt 类型做专门处理，包括将信号转换为托管事件（见下节）、通过 `deleteLater` 释放 `QObject`，以及在适用时转换 `QString` 与 UTF-8 字符串（可用 `--use-delete-later false` 关闭 `deleteLater`）。请确保 Clang 参数与项目使用的 Qt 版本及构建配置一致。

#### 信号连接的托管形态

每个信号生成一个标准 .NET **事件**，用 `EventHandler<TEventArgs>`，名称就是信号名：

```csharp
public event EventHandler<StateChangedEventArgs> StateChanged;
```

订阅与退订由 `add` / `remove` 访问器分别建立和断开一条原生连接：

- **每次 `+=` 建立一条独立的原生连接**，连接句柄按委托记进宿主内部的 `ConcurrentDictionary<Delegate, ImmutableArray<QtShimConnection>>`；`-=` 按同一个委托查回它建立的连接并释放，释放即断开原生连接、并回收回调上下文。行为与 C# 原生事件一致：同一处理器订阅几次就有几条连接，退订各移除一条，退订从未订阅过的委托不会新增条目。
- **事件参数是独立的公开类型**，单独写成 `<宿主类名><信号名>EventArgs.g.d.cs`，用主构造函数承接全部只读属性，实例创建后不可变。无参信号直接用 `System.EventArgs`，不生成空类型。
  - 类型名带**宿主类前缀**：不同 Qt 类常有同名信号（`Clicked`、`TextChanged`、`StateChanged`…），而事件参数是命名空间下的公开类型，不带前缀就会互相撞名，只能靠 `_2` 后缀消歧。带上类名后每个类型的名字都自带出处，也不再依赖处理顺序。
  - 同一个类里的**重载信号**（如 `QCompleter::activated` 与 `activated(QString)`）仍会保留原生导出里的 `_2` 区分，因为它们在 C 导出层就是两个不同的符号；此时事件名同样是 `Activated` 与 `Activated_2`。
- **事件 `sender` 就是宿主实例本身**；信号的形参映射为事件参数对象的 `Arg1`、`Arg2`… 只读属性，原生类型写在各自的 XML 注释里。
- 连接句柄是 `SafeHandle` 派生类，`ReleaseHandle` 先调用断开函数（默认 `qt_shim_disconnect`，可用 `--disconnect-function-name` 指定），再解除回调上下文的固定；显式 `Dispose` 立即断开，忘记时由终结器兜底。
- 回调在原生栈上同步执行，处理器抛出的异常既不会抛回原生代码，也不会被静默吞掉：转发函数捕获后交给 `AppDomain.UnhandledException`，由进程兜底处理。

用法示例：

```csharp
// animation 是某个 QAbstractAnimation 派生对象的句柄（构造方式由该类型自身的工厂/构造函数提供）
EventHandler<CppShimQAbstractAnimationStateChangedEventArgs> handler = (sender, e) =>
    Console.WriteLine($"{sender} 的状态从 {e.Arg1} 变成 {e.Arg2}");

animation.StateChanged += handler;   // 订阅，建立一条原生连接
animation.StateChanged -= handler;   // 退订，断开同一次订阅建立的连接
```

### 句柄类型

所有不透明句柄都生成为 `SafeHandle` 派生类，有两种公开构造函数：

- `Xxx(nint handle, bool ownsHandle)`——用原生指针构造。`ownsHandle: true` 接管所有权（释放即释放原生对象），`false` 只借用（释放不产生原生副作用）。
- `Xxx()`——只构造无效句柄，供 `SafeHandleMarshaller<T>.ManagedToUnmanagedOut` 在封送返回值时先占位；它**不拥有任何原生对象**，创建请用静态工厂（无参 `create`）或带参数的构造函数。


## 生成器选项

选项按子命令需要分层声明：通用绑定参数三个子命令都有，native shim 参数只有 `cpp`/`qt` 有，Qt 特化的三项只有 `qt` 有。因此 `c` 的命令行里不会出现任何 shim 参数。

### 通用选项（`c`、`cpp`、`qt`）

| 选项 | 默认值 | 说明 |
| --- | --- | --- |
| `--header` | 无 | 要解析的头文件；可重复指定，一次也可给多个，至少需要一个。 |
| `--namespace`、`-n` | `OBSharp.Interop.Generated` | 生成的 C# 命名空间。 |
| `--library-name`、`-l` | `native` | `LibraryImport` 使用的原生库名。 |
| `--library-manifest` | 无 | 导出符号到共享库名的映射清单；给出后每个函数按清单指向真正包含它的库。 |
| `--type-definition-output` | `Generated/type_define` | 阶段 1 类型定义的输出目录。 |
| `--native-method-output` | `Generated/native_method` | 阶段 2 原生导入声明的输出目录。 |
| `--managed-method-output` | `Generated/managed_method` | 阶段 3 托管封装的输出目录。 |
| `--constant-output` | `Generated/constant` | 阶段 4 常量的输出目录。 |
| `--native-method-accessibility` | `private` | 阶段 2 导入方法的访问修饰符；默认为 `private`，使同类型内的封装可直接调用。 |
| `--default-native-methods-class-name` | `NativeMethods` | 匹配不到宿主类型的函数与封装归入的类名。 |
| `--trim-prefix` | 无 | 生成**托管标识符**时要剥掉的原生前缀（例如 `obs`），可重复指定。只影响类型、枚举项、函数与字段的托管名；原生符号名、`EntryPoint`、库名与注释里的原生拼写保持不变。匹配忽略大小写与下划线，`obs`、`obs_` 等价。剥完为空（整个名字就是前缀）或剥完以数字开头（`obs123` → `123`）时**不剥这条前缀**，保留原名，避免产出 `_123` 这类看不出出处的标识符。 |
| `--exclude-system-headers` | 关闭 | 把 `-isystem` 传入的头文件视为**外部库**：其中的导出函数不收集，其中的类型只引用、不生成定义（见下面的[一个翻译单元里的多个库](#一个翻译单元里的多个库)）。 |
| `--external-trim-prefix` | 沿用 `--trim-prefix` | 引用**外部库类型**时要剥掉的原生前缀，通常填另一趟的 `--trim-prefix`。两趟前缀不同时必须显式给出，否则外部库类型名与另一趟不一致，外层命名空间解析不到。 |
| `--exclude-symbol` | 无 | 不生成绑定的原生导出符号，可重复指定。用于让调用方手写维护某些 API：只跳过这些符号的函数声明，签名里出现的类型仍照常生成。 |
| `--keywords` | C# 关键字列表 | 生成标识符时用于避让的关键字集合，可覆盖。 |
| `--methods-per-file` | `128` | 每个托管方法文件最多包含的方法或属性数量。 |
| `--four-byte-boolean` | 关闭 | 将 `bool` 按 4 字节 `UnmanagedType.Bool` 封送；默认按 1 字节 `UnmanagedType.I1`。 |
| `--safe-handle-base-type` | `global::System.Runtime.InteropServices.SafeHandle` | 生成的句柄类所派生的基类型。可给句柄套一层自有基类（例如统一实现断开/释放语义）；该类型必须派生自 `SafeHandle`，其余成员仍按 SafeHandle 的约定生成。 |
| `--string-marshaller` | UTF-8 封送 | 为 `const char*` 参数指定自定义 marshaller 类型名。 |
| `--return-string-marshaller` | UTF-8 封送 | 为 `const char*` 返回值指定自定义 marshaller 类型名；借用返回的字符串应换成只复制、不释放的 marshaller。 |

| `--native-type-name-attribute` | 无 | 记录原生类型名的自定义特性；为空时用注释记录原生拼写。 |
| `--map-type` | 内置映射表 | 原生类型到托管类型的映射，格式为 `原生类型=托管类型`；可重复指定，指定的项覆盖内置映射，其余内置项保持不变。 |
| `--quiet` | 关闭 | 不输出中文进度信息（跳过提示与生成统计），只保留错误信息。CMake 3.20 的 `execute_process` 只能按 ANSI 捕获输出，中文进度在其日志中会乱码，此时可开启本开关。 |

`--map-type` 的取值形如 `原生类型=托管类型`，可以重复指定，例如 `--map-type "int=System.Int64" --map-type "size_t=System.UInt64"`。指定的项覆盖内置映射，未指定的内置项保持不变。

### native shim 选项（仅 `cpp` 与 `qt`）

| 选项 | 默认值 | 说明 |
| --- | --- | --- |
| `--native-output` | `Generated/native` | native 产物目录：shim 头文件、实现、PCH 与 CMake 清单都写在这里。 |
| `--native-name` | `cpp_shim` | native 产物基名，同时作为 CMake 目标名；产出 `<基名>.h` / `<基名>.pch.h` / `<基名>.cmake`。 |
| `--export-prefix` | `cpp_shim` | C 侧句柄与导出符号的前缀。 |
| `--max-exports-per-library` | `65535` | 每个共享库的最大导出符号数，即 PE 导出表上限；超出后按库序号拆成多个库。 |
| `--max-exports-per-source` | `4096` | 每个实现文件的最大导出数，用于把单个 `.cpp` 控制在不影响编译耗时的规模。 |
| `--write-marshaller` | 开启 | 是否写出转换头文件；同一项目分批生成时置为关闭以避免重复。 |
| `--relative-includes` | 关闭 | 把 `<native-name>.pch.h` 里的 `#include` 改写为相对 `--native-output` 的路径，便于 ccache/sccache 跨机器复用。默认关闭时写绝对路径。 |
| `--library-manifest-output-name` | `cpp_shim_libraries.txt` | 导出符号到所属库名的映射清单文件名，写入 `--native-output` 目录。 |

### Qt 独有选项（仅 `qt`）

| 选项 | 默认值 | 说明 |
| --- | --- | --- |
| `--connection-type-name` | `qt_shim_connection` | 信号连接句柄的 C 侧类型名。 |
| `--disconnect-function-name` | `qt_shim_disconnect` | 断开信号连接并释放连接句柄的函数名。 |
| `--use-delete-later` | 开启 | `QObject` 派生类型是否用 `deleteLater` 释放；关闭后回退为 `delete`。 |

自定义 marshaller 参数只需填写类型名，例如 `MyStringMarshaller`；生成代码会使用 `MarshalUsing(typeof(MyStringMarshaller))`。自定义类型必须能被生成后的 C# 代码访问，并符合 .NET interop marshalling 的要求。

`--nullable-handle-marshaller` 指定后：包装 API 的句柄参数是 `Xxx?`，导入声明是 `[MarshalUsing(typeof(该类型))] SafeHandle?`，同一个 marshaller 覆盖所有生成的句柄类型；marshaller 需按 `[CustomMarshaller(typeof(SafeHandle), MarshalMode.ManagedToUnmanagedIn, typeof(...))]` 声明。句柄**返回值**不受该开关影响，始终映射为普通 `Xxx`，由 .NET 内置的 `SafeHandleMarshaller<T>.ManagedToUnmanagedOut` 处理。

### 变参函数

自 alpha.7 起移除了 `--allow-variadic` 开关，**变参函数默认只绑定 `...` 之前的固定参数**：

- C# 方法只包含 `...` 之前的参数，不生成 `params` 数组，调用时无法再传入变参实参；例如 `void blog(int log_level, const char *format, ...);` 生成 `blog(int log_level, [MarshalAs(UnmanagedType.LPUTF8Str)] string? format)`。
- XML 文档注释中的原生声明保留 `...`，例如 `<c>void blog(int, const char *, ...)</c>`，并附一条说明。
- 变参函数指针（如结构体字段 `int (*handler)(const char*, ...)`）仍会被**跳过**，并在 stderr 打印跳过提示。
- 只有当声明里真的写了 `...` 才算变参：`int (*handler)()` 这类**未声明形参表**的旧式声明（K&R 风格，libclang 报为 `CXType_FunctionNoProto`）与 `int (*handler)(void)` 等价，会照常生成为 `delegate* unmanaged[Cdecl]<...>`，不会被跳过。

> 注意：只绑定定参部分并不能解决变参调用本身的 ABI 问题。在 x86-64 SysV（Linux/macOS）上，调用变参函数时调用方需通过 `AL` 寄存器告知使用的向量寄存器个数；`LibraryImport` 生成的调用不会设置该寄存器，若原生函数经由 `va_arg` 读取浮点变参，行为是未定义的。只有当原生函数不读取浮点变参，或平台/调用约定不依赖 `AL`（例如 Windows x64）时，这样生成的绑定才可信赖。

## 类型映射概览

### C 声明

- 常见 C 整数和浮点类型映射到对应的 C# 基本类型；`long` 和 `unsigned long` 分别映射为 `CLong` 和 `CULong`。
- `size_t` 和 `uintptr_t` 映射为随进程位数变化的 `nuint`；`ptrdiff_t`、`ssize_t` 和 `intptr_t` 映射为 `nint`。定宽整数按原生符号性映射为对应的 C# 整数类型；普通 `char` 映射为 `byte`，`signed char` 映射为 `sbyte`。
- `const char*` 参数和返回值默认按 UTF-8 字符串处理；可分别通过 `--string-marshaller` 和 `--return-string-marshaller` 指定自定义 marshaller。
- `bool` 参数和返回值默认使用 1 字节封送；`--four-byte-boolean` 可切换为 4 字节封送。
- 函数指针生成为 `delegate* unmanaged`；数组以指针形式表示。
- 完整定义的结构体、联合体和枚举会生成对应 C# 类型；结构体中的定长数组使用 `InlineArray`。
- 匿名枚举没有类型名，会按枚举项的公共前缀**合成一个具名枚举**，见下。
- 对象及不透明结构体指针可生成为 `SafeHandle`。符合常见释放函数形式的声明（例如接收单个不透明指针、返回 `void` 且函数名包含 `destroy`、`free`、`release`、`close` 或 `delete`）可用于关联句柄释放操作。句柄参数默认生成 `Xxx`；指定 `--nullable-handle-marshaller` 后，包装 API 生成 `Xxx?`，允许把托管 `null` 传给原生 NULL，导入声明一侧仍是 `SafeHandle?`。

#### 匿名枚举的合成类型

`enum { LOG_ERROR = 100, LOG_WARNING = 200, ... };` 这类声明没有枚举名，枚举项也就没有可引用的托管类型。生成器按**每个枚举声明**的枚举项最长公共前缀把它合成成一个具名枚举：

- 类型名取自公共前缀，回退到最后一个下划线保证前缀停在词边界上（`OBS_NAL_SLICE` 与 `OBS_NAL_SLICE_DPA` 的公共前缀是 `OBS_NAL_SLICE`，回退成 `OBS_NAL_`，否则成员名会出现空串）；再去掉 `--trim-prefix` 指定的前缀，转帕斯卡命名。重名时追加 `Enum` 后缀。
- 成员名是去掉公共前缀后剩下的部分转帕斯卡命名，原生拼写保留在每个成员的 XML 注释里。

```c
enum { LOG_ERROR = 100, LOG_WARNING = 200, LOG_INFO = 300, LOG_DEBUG = 400 };
```

```csharp
public enum Log : int
{
    /// <summary>
    /// 原生枚举项：<c>LOG_ERROR</c>。
    /// </summary>
    Error = 100,
    // ...
}
```

- 枚举项**不再额外生成 `const` 常量**：值已经落在枚举成员上，重复一份没有意义。
- 类型注释里写的是合成的原生拼写 `enum LOG_`（匿名枚举的真实拼写带源码绝对路径，既不跨机器稳定，也会让多趟产物按原生类型配对时对不上）。
- 枚举项之间没有公共下划线前缀时（`enum { FOO, FOOBAR };` 这类），退回按声明序号生成的匿名名，成员名保持原生拼写。
- 常量只从 `--header` 列出的头文件收集（避免把标准库与系统头的常量当成导出候选）。枚举项在哪个文件里，就把哪个文件列进 `--header`：OBS 的 `LOG_*` 在 `libobs/util/base.h`，不列出它就拿不到。

#### 句柄类型的构造与工厂

- 每个句柄类都有两个公开构造函数：`Xxx(nint handle, bool ownsHandle)` 用原生指针构造（`ownsHandle: true` 接管所有权，`false` 只借用原生对象，释放时不产生原生副作用）；`Xxx()` 只构造**无效句柄**（`IsInvalid == true`），不拥有任何原生对象，也不会调用任何原生函数。之所以必须有后者，是因为 .NET 在把原生返回值封送成 `SafeHandle` 时会先调用公开无参构造函数、再注入原生指针；若该构造函数里创建原生对象，每次返回值封送都会先多创建一个对象再被覆盖，造成泄漏。
- 无参 `create` 函数（如 `obs_data_create`）生成**静态工厂**：`public static Xxx Create() => xxx_create();`，由它接管新句柄的所有权。
- 带参数的 `create` 函数生成托管**构造函数重载**，例如 `public Xxx(int a)`：它先取出导入层已构造好的句柄，再把原生指针接过来并置旧实例无效（所有权只归一处）。
- 因此 `new Xxx()` 与 `Xxx.Create()` 语义不同：前者只得到一个无效句柄，后者才真正创建原生对象。
- 句柄类型的业务成员若与 `SafeHandle` 的公开成员（`IsInvalid`、`Handle`、`Close`、`Dispose` 等）重名，托管侧成员名会**追加一个下划线**（例如 `IsInvalid` → `IsInvalid_`），并在 XML 文档注释里说明原因；C 侧导出符号名不变。
- 任何宿主的业务成员若与 `object` 的公开成员（`GetType`、`ToString`、`Equals`、`GetHashCode` 等）重名，同样**追加一个下划线**（例如原生 `obs_service_get_type` 生成 `GetType_`）。否则会隐藏继承来的成员并触发 CS0108。

### C++ 转发

`cpp` 子命令会为头文件中的可处理 C++ 类和枚举生成 C 式导出。该模式支持常见标量、枚举、类对象和指针，以及部分字符串和 `std::vector` 转换。指向未在指定头文件中发现定义的 C++ 类的指针会回退为 `nint`，不会仅因指针类型无法细化映射而跳过。模板特化指针使用 C# 泛型不透明结构体（例如 `QList<nint>*`），避免把 C++ 模板拼写直接当作 C# 标识符；跨模块的不透明指针不会重复声明冲突的托管类型。具体可处理的类型取决于声明形式以及传入的 Clang 参数。

`qt` 子命令的自动数组转换支持元素为 C 基本类型或指针的 `QList<T>`；托管 API 使用 `ReadOnlySpan<T>`，指针元素以 `nint` 表示，native 边界使用元素指针与 `size_t`，并在 C++ 包装中转换为 `QList<T>`。返回值会复制到托管内存后以只读跨度返回。其他复杂值类型的 `QList<T>` 尚未支持自动跨度转换。`size_t`、`uintptr_t` 等无符号原生宽度整数映射为 `nuint`；`ptrdiff_t` 等有符号原生宽度整数映射为 `nint`，宽度均随目标平台变化。

## 注意事项

- 生成器只分析指定头文件中的声明；包含目录、宏定义、平台宏和语言标准等配置应通过 `--` 传给 Clang。
- `--` 之后的参数会原样传递，不会由生成器自动补充。请为 C 头文件和 C++ 头文件分别提供合适的语言标准和编译配置。
- C# 绑定仅描述互操作声明，不会构建、复制或部署目标原生库。
- 生成器会清理 C# 输出目录中的旧 `*.g.cs` 文件后再写入新结果；请将该目录专用于生成文件。
- 遇到无法映射的类型或 Clang 解析错误时，请先检查头文件及其编译参数；部分不支持的类型可能会被跳过。

## 许可证

本项目使用 MIT 许可证，详见 [`LICENSE`](./LICENSE)。
