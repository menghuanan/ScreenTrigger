# Lua 脚本 API v1

## 从录制草稿生成 Lua（TASK-034）

在「编辑脚本」点击「结束并编辑」打开录制草稿，切换到 Lua 后可校验、保存和重新打开。`wait(seconds)` 表达动作间隔。`click_anchor(anchor,button?,clicks?,hold_ms?)` 保留点击的按住时间。`drag_anchor(points,duration_ms)` 依序经过比例点，`scroll_anchor(anchor,delta_raw)` 在指定位置发送有符号的原始滚轮增量。每个滚轮刻度为 120。`recorded_keys(scope,events)` 接受配对完整的按下和抬起，按各自的 `offset_ms` 执行。中文输入法保留实际键序。回放前在「开始工作」重新选择窗口、选区或单屏。

## 从脚本草稿取点（TASK-032）

脚本页允许手填物理 X、Y，或从指定显示器取点后回填。点击“插入 click_at”将草稿点写入源码的当前选区。例如物理点 (300,400) 生成 `click_at(300, 400)`，仍使用已有运行租约和前台输入边界。

## 按本次运行范围定位（TASK-031）

`click_anchor(anchor,button?,clicks?)` 在本次运行的实际范围点击。例：`click_anchor({version=1,scope='window',strategy='relative',reference_width=101,reference_height=51,x=50,y=25})`。`offset` 保持局部物理偏移，`relative` 按各轴比例定位。窗口重新绑定或移动后使用当前客户区几何。旧 `click_at(x,y)` 始终使用绝对物理坐标。

运行时目标是 Lua 5.4。WinUI 3 编辑器和调试器经已注册命令保存源码、读取诊断及暂停快照，用户脚本通过本页的宿主 API 操作。脚本只引用已保存 script_id/target_id，不传任意本地路径。Lua 秒数在宿主边界转为整数毫秒（向上取整）；物理像素和数据类型见 [02](02-数据结构.md)。

## 环境、返回和错误

全局 `args` 为本次调用参数副本；`SCRIPT_ID` 当前脚本 ID；`EXECUTION_ID` 根执行 ID；`API_VERSION="1"`。`args.match` 只由监控成功动作注入，值为 RecognitionResult；`args.failure` 只由监控超时动作注入 `{reason="timeout",attempts=integer,target_id=string}`。参数名必须在脚本元数据声明。

可用基础库为宿主审核的 Lua base/string/table/math/utf8 子集；用户环境不提供 io、os、package、require、load、loadfile、dofile、debug、Python bridge。调试 hook 保留在宿主私有状态。宿主函数只收发 JsonValue/普通 Lua 数据，不返回 Python 对象。该能力边界不构成恶意脚本安全沙箱，首版运行用户自写、可信脚本。

API 普通错误抛出 table `{code,message,details}`，可用 `pcall` 捕获；引擎在顶层归一化 Lua 原生错误。未命中按函数定义返回 false/空表，不抛异常。取消/停止是控制信号：即使 pcall 截获内部异常，执行闸门仍关闭且 hook 会继续退出，不可借此继续输入。运行结束只返回一个 JSON 可序列化值，无 return 为 null。

控制器在动作尚未派发且收到 `WINDOW_UNAVAILABLE` 时挂起当前 API，进入 `paused`。用户恢复后重新检查上下文，目标类 API 重新识别。若已部分派发，释放持有输入，报告 `INPUT_FAILED` 并终止。明确尚未派发且收到 `STALE_FRAME` 时，`click_target`、`move_to_target` 和 `click_text_v2` 各自最多重新采样一次，仍过期则抛错。部分派发或结果未知均不得重播。其他 API 不自动重试。
## 目标检测

表中 `?` 表示可选，签名是说明文本。

| 函数 | 参数及默认 | 返回 | 行为 |
|---|---|---|---|
| `find_target(target_id, region?)` | region=nil 使用当前有效识别区 | found:boolean, matches:Match[] | 单次当前帧，不等待；未命中 false,{} |
| `wait_for_target(target_id, timeout?, interval?)` | timeout=30s，0 无限；interval=nil 用运行频率 | found:boolean, match:Match或nil | 匹配取首个；等待到期 false,nil |
| `wait_for_any_target(target_ids, timeout?)` | 1–100 ID，无重复，timeout=30s | target_id或nil, Match或nil | 每轮同帧；按入参数组顺序取第一个命中目标 |
| `wait_for_all_targets(target_ids, timeout?)` | 同上 | found:boolean, map[target_id]=Match | 必须同一帧全部出现；超时 false,{}，不累计不同时间结果 |
| `wait_until_target_disappear(target_id, timeout?)` | timeout=30s | boolean | 当前已无目标立即 true；超时 false |

Match 含 target_id、sample_no、space、bbox、center、confidence、geometry_revision、evidence；**没有含糊的顶层 x/y**。`matches[1].center.x` 才是建议点击点。region 参数只能缩小当前识别区，不能越出或切换窗口；传 image_pixel 给屏幕检测拒绝。等待函数不吞掉引擎异常，timeout 只是“等待目标”的期限。

## 鼠标与键盘

输入 API 无返回值，异常时抛出错误；target 便利方法额外返回是否匹配。所有坐标为 screen_physical，允许负坐标但必须位于允许显示器/客户区。输入成功仅表示派发完成，不保证应用完成业务。

| 函数 | 参数/默认 | 语义 |
|---|---|---|
| `move_to(x,y,duration?)` | integer 坐标；duration=.2，0–5s | 受检查路径移动 |
| `move_to_target(id,offset_x?,offset_y?,duration?)` | 偏移=0；duration=.2 | 重新识别，移动至首个 Match.center+偏移；未命中 false，成功 true |
| `click(button?,clicks?)` | button=left，left/right/middle；clicks=1，1–2 | 当前指针位置点击，也做边界校验 |
| `click_at(x,y,button?,clicks?)` | 同上 | 先校验整个动作，移动再点击 |
| `click_target(id,offset_x?,offset_y?,button?)` | 偏移=0；button=left | 新帧重新识别；未命中 false，无输入；成功 true |
| `drag(from_x,from_y,to_x,to_y,duration?)` | duration=1s，0–5s | 左键拖拽；起终点及路径均合法才执行，终止时释放 |
| `scroll(delta)` | integer，-100..100，0 无动作 | 正数向上，单位滚轮格 |
| `press_key(key)` | 标准键名 | 按下并释放 |
| `key_down(key)` / `key_up(key)` | 标准键名 | 持有记账；重复 down 幂等；只释放本执行持有的键 |
| `hotkey(...keys)` | 1–5 个不同标准键名 | 依序按下、逆序释放，异常亦清理 |
| `type_text(text,interval?)` | ≤10000 Unicode 字符；interval=.05s，0–5s | Unicode 输入；不操作剪贴板 |

表中的移动时长和文字输入间隔为出厂默认值。省略这两个参数时，执行使用启动时设置中的 `input.move_duration_ms` 和 `input.type_interval_ms`。显式参数以秒为单位。

键名不区分大小写：a–z、0–9、F1–F12、up/down/left/right、enter/space/tab/backspace/delete/esc、ctrl/shift/alt/win、home/end/pageup/pagedown/insert/printscreen。不支持的键名先拒绝。系统保留快捷键不保证模拟成功。

`click_target` 不复用 wait_for_target 的旧坐标；中间窗口移动会作废旧帧。直接 `click_at` 使用调用者提供的数值，只做当前几何与边界校验，不负责证明内容仍是原目标；面向目标操作建议用 click_target。当 offset 后点不合法时拒绝，不裁剪。

当前脚本通过已有 `find_target` 使用已装配的目标识别能力。目标检测扩展 v1 在 Provider 边界验证类别、源帧和取消状态。本版 Lua 没有可调用的 YOLO 推理函数。[识别能力](03-IPC协议.md#目标检测扩展契约-v1)

## 图像与 OCR

用户在运行设置选定 TXT 后，`ocr` 对本次成功识别的 TextBlock 排版并写入；空数组保留文件。区域监控直接使用当次采样保留的同一帧识别文字。识别事件有相同内容时按各自的采样次数分别写入。路径、授权令牌和任意文件写入函数不暴露给 Lua。

| 函数 | 参数/默认 | 返回/语义 |
|---|---|---|
| `capture_screen(region?)` | nil 当前识别区 | ImageRef table；不可写文件 |
| `release_image(image)` | 当前执行拥有的 ImageRef | 无返回，幂等释放 |
| `ocr(image?,region?,model_id?,export?)` | image=nil 则捕获，model_id=nil 使用配置。export 缺省沿用本次运行的 TXT 授权，false 仅读取，true 要求已授权 TXT | TextBlock[]；无文字空数组；缺模型抛错 |
| `find_text(text,match_mode?,region?)` | 非空字符串，match_mode=exact，可 contains/fuzzy | found:boolean, TextBlock[]；使用配置模型及 02 默认匹配阈值 |
| `find_color(params,region?)` | params 为 02 ColorParams | found:boolean,Candidate[] |
| `get_pixel_color(x,y)` | 识别区内屏幕物理 Point | `{r,g,b}`；单像素读取不要求 10×10 |

ocr 的 image 非 nil 时 region 是该图的 image_pixel 子区；nil 时 region 是当前屏幕/窗口子区，不得同时跨空间。OCR 返回的是原始文本而不是用户输入的查询串；用户据 confidence 判断，不用错误的默认文字替代失败。模板/轮廓通过配置目标调用 find_target，首版不提供第二套 Lua 原始模板参数接口。

## 控制与工具

| 函数/值 | 参数/默认 | 返回/约束 |
|---|---|---|
| `wait(seconds)` | number≥0 | 可取消等待，不堵塞 IPC；wait(0) 让出执行 |
| `wait_random(min,max)` | 0≤min≤max | 同 wait |
| `log(message,level?)` | string≤4096字符；level=info，debug/info/warning/error | 写结构化日志；普通模式不弹窗 |
| `print(...)` | 标量/可 tostring 的值 | 重定向脚本日志，禁止直接写协议 stdout |
| `stop_script(reason?)` | reason="script_requested" | 请求终止整个执行树，不正常返回；终态 cancelled |
| `should_stop()` | 无 | boolean；只能用来友好结束，不是唯一停止机制 |
| `set_recognition_frequency(hz)` | 0.1–30 | 本根执行频率，下次 tick 生效；不改全局 config |
| `get_mouse_position()` | 无 | x,y 物理坐标，经宿主只读 query_pointer 获取 |
| `get_screen_size(display_id?)` | 默认运行显示器，绑定时客户区所在显示器 | width,height；左上原点需用区域配置，不能假设为 0 |
| `get_time()` | 无 | 单调秒数，用于相对计时，不是日历时间 |
| `random(min?,max?)` | 无参数→[0,1)，有参数需两整数 min≤max | 对应范围随机数；不用作安全 ID |
| `beep(frequency?,duration?)` | 800Hz/.2s；37–32767Hz，0–5s | 可取消提示音 |
| `json_array(table)` | 连续 1..n 的 table | JSON 数组标记，支持空数组 |
| `json_null` | 宿主唯一哨兵 | 仅用于 JSON null 序列化，不能作为 Python 对象反射 |

原稿中的 clipboard/paste_text、任意表达式执行属于扩展候选，首版不公开；原稿路径式 call_script 不延续。核心需求不依赖这些扩展。

## 脚本互调

`call_script(script_id:string,args?:table={}) -> JsonValue`

1. 使用运行启动时的脚本目录快照查 ID；不接受 `.lua` 路径，SCRIPT_NOT_FOUND 明确报错。
2. 按子脚本参数定义验证并进行 JSON 值复制；顶层 args 必须对象。
3. 创建子调用环境；继承区域、绑定、输入租约、根期限、取消和调试状态，不共享局部/global table。
4. 同步等待一个返回值；返回再复制到父 Lua 环境。错误附 child script_id/line/call_stack，默认传播。
5. 根深度为 1，最多 5；达到上限先报 CALL_DEPTH_EXCEEDED，不创建第 6 个 VM。父/子手动停止均停止根。

不可把两个返回值 `return true, data` 当协议；用 `{ok=true,data=...}`。JSON 空数组用 json_array，空对象 `{}`；含 null 用 json_null。结果转换失败是 SERIALIZATION_ERROR，不能静默扔掉字段。

## 示例

以下 ID 为占位，创建对应目标/脚本后替换；示例证明调用形状，尚未经过真实 Lua/桌面运行验证。更多操作教程见[脚本入门](user/脚本入门.md)。

```lua
-- 等待目标，输出样本编号；点击前重新定位
local found, match = wait_for_target("target-id", 10)
if not found then
  log("等待超时，未执行点击")
  return {ok = false, reason = "timeout"}
end
log("命中样本 " .. match.sample_no)
local clicked = click_target("target-id")
return {ok = clicked, sample_no = match.sample_no}
```

```lua
-- 子脚本：元数据声明 a、b 均为 required number
return {sum = args.a + args.b, values = json_array({args.a, args.b})}
```

```lua
-- 父脚本：业务错误可捕获，默认不重试含键鼠副作用的调用
local ok, result = pcall(function()
  return call_script("calculator-script-id", {a = 12, b = 30})
end)
if not ok then
  log("子脚本失败: " .. tostring(result.code or result), "error")
  return {ok = false}
end
return {ok = true, sum = result.sum}
```

```lua
-- 监控成功动作：脚本元数据声明 required match:object
local hit = args.match.matches[1]
log("监控命中 " .. hit.sample_no)
-- 使用稳定目标 ID 重新定位，不按已过期的帧坐标点击
return {clicked = click_target(hit.target_id)}
```

get_stack 返回断点处实际可见的 Lua 用户帧。普通子调用保留父帧和局部变量，Lua 消除尾调用帧时仍保留宿主的逻辑调用链，错误中的 call_stack 按根到子排列。行号按实际保存的用户源码计算。调试器在宿主中复制变量快照并按深度、总项数和字符串长度截断；相同 table 的后续引用返回 reference_id。调试操作和历史管理通过桌面宿主提供。

备份与恢复由设置页或离线管理命令调用。Lua 的能力表保持封闭，活动执行期间宿主拒绝切换目录快照。

后续自动化版本中，ocr 的 model_id 继续指识别端。相应管线首次使用时加载；已移除的模型引用保留原值并返回 MODEL_UNAVAILABLE。脚本未获得模型介质目录访问或安装权限。
## ORB 目标

将目标的锚点叶设为 `feature_match` 后使用既有 `find_target`。命中时返回当前帧的最佳单个纹理实例；无合格实例时沿用未命中语义。`click_target` 继续执行几何修订、区域、租约与停止检查。
## 单动作策略

在脚本编辑器保存动作策略作为该脚本默认。调用 `action_with_policy(options, api_name, ...)` 覆盖一次已注册的输入动作，包括 `click_anchor` 和 `click_target`。例如 `action_with_policy({version=1,curve=false,offset={x={0,0},y={0,1}}},"click_at",300,400)`。未提供的项继承脚本默认。曲线用于移动、点击、拖动，偏移仅用于点击，延迟作用于全部输入动作；脚本级选项只作用于适用的动作，显式的非法动作覆盖在派发前报错。

## 后台读取绑定客户区

在运行设置中绑定窗口并选择后台读取后，`capture_screen`、`get_pixel_color`、OCR 和目标监控从所选窗口的客户区取像。客户区 ROI 继续使用绑定坐标，`get_pixel_color(x,y)` 继续接收屏幕物理坐标。运行使用启动时选定的模式。最小化会暂停执行，还原后由用户恢复。
显式选择绑定窗口后台模式时，点击、左拖、滚轮、常规按键和组合键沿用现有 Lua 调用。鼠标位置及无参数位置查询来自该租约的虚拟指针。后台动作仅对目标声明并支持的消息类型派发，保留焦点和真实指针。
用户端从「开始工作」指定范围和脚本并启动执行。「编辑脚本」的装配台生成普通 Lua，手写代码和录制草稿均可在 Lua 模式维护。

## 单值识别接口（结果格式 2）

旧签名、默认值、返回次序与 nil 见上表。旧 find_target、find_text、find_color 解构布尔及数组，旧 ocr 返回块，像素和截图返回对象，等待取首项、映射或布尔，目标动作返回布尔。旧调用丢失的来源、计时、截断、最终观察及动作确认见[新字段](02-数据结构.md)。

在原函数名后加 _v2，参数顺序不变，单值 table 返回。提供 find_target_v2、find_text_v2、find_color_v2、ocr_v2、get_pixel_color_v2、capture_screen_v2、wait_for_target_v2、wait_for_any_target_v2、wait_for_all_targets_v2、wait_until_target_disappear_v2、click_target_v2、move_to_target_v2、click_text_v2、wait_for_text_v2 和 wait_until_text_disappear_v2。只有 ocr_v2 第四参数明确为 true 且已授权才写 TXT；find_text_v2、click_text_v2、wait_for_text_v2 与 wait_until_text_disappear_v2 均为只读 OCR，不写入 TXT。截图仍须 release_image(r.data.image)。空数组沿用 json_array，显式空值为 json_null，缺省字段为 nil。旧 API_VERSION 不变。

- `find_text_v2(text, match_mode?, region?, options?)`：options 可传数值 `min_confidence`（0–1）或对象 `{min_confidence?, case_sensitive?, fuzzy_threshold?, match_index?, granularity?}`。命中块按从上到下、从左到右阅读顺序排列；指定 `match_index ≥ 1` 时仅取对应序号项，越界返回空结果而不回落首项。当前仅提供整块文字框（`granularity="block"`，包含/模糊匹配返回所属整块范围；请求子串字符坐标报 `CAPABILITY_DENIED`）。`region` 可传完整 `Region` 或仅含 `{x, y, width, height}` 的运行区子矩形。
- `click_text_v2(text, match_mode?, offset_x?, offset_y?, button?, options?)`（或 `click_text_v2(text, options)`）：点击的 options.region 限定当前运行区的子矩形，等待和定位使用位置参数传区，不接受 options.region。每次先在新帧只读定位并按 `match_index`（默认 1）选取文字块中心加偏移，再按目标点击的几何修订、租约、越界与停止检查派发；未命中返回 `found=false, dispatch.dispatched=false` 且零输入；未派发遇 `STALE_FRAME` 至多重新识别一次，已部分派发或结果未知不重试。
- `wait_for_text_v2(text, match_mode?, timeout?, interval?, region?, options?)` 与 `wait_until_text_disappear_v2(text, match_mode?, timeout?, interval?, region?, options?)`：复用文字匹配与结构化等待调度（每轮只采一帧且不写 TXT，timeout 默认 30 秒、0 为无限可取消，暂停期间不消耗等待计时，OCR 缺模型/故障按原错误通道返回，不视作消失）。`wait_until_target_disappear_v2` 亦支持可选第三参数 `interval`。`get_time()` 返回当前执行不含暂停时段的单调秒数，供脚本相对计时使用。

```lua
local r = find_text_v2("确定")
local hit = r.found and r.matches[1].confidence >= 0.9
return {hit=hit, matches=r.matches}
```

## 变量处理（084–088）

装配台把运算、字面文本处理、本次调用计数和数组操作生成普通 Lua 5.4。变量与常量分开编码。两个新增函数只在脚本 VM 内注册，沿用现有 JSON 桥、取消信号和错误表，装配台通过 preview_regex 预览固定样本，提取规则与运行时一致。

- `regex_extract_v2(text, pattern, group, mode)` 使用 Python re。group 为非负整数，0 表示整体。模式 first 返回首个捕获文本，未命中或可选组未参与返回 json_null。all 返回按顺序非重叠匹配的数组，无匹配为 []，未参与的组保留 json_null。零长度命中是空串。例 `regex_extract_v2("订单 AB-123，金额 45.60", [[金额 (\d+\.\d+)]], 1, "first")` 返回 "45.60"。
- `execution_counter_v2(name, op, value, include_children)` 返回整次执行内的当前整数。init 仅首次设初值，add 加有符号增量，reset 重新设值，read 只读（传 0）。未初始化读作 0。子调用传 false 只读，传 true 与根共享同名值。每次实际执行一次更新，查询状态不计数。根结束即清除，无磁盘写入。

## 画面变化与进度

四个入口各接收一张选项表，返回 v2。region 为当前运行空间的矩形，省略时取运行区，进度必须指定完整内区。color 为 {r=255,g=0,b=0} 形式，tolerance 为 0–255 的整数，对 RGB 各通道分别应用，默认 0。等待均支持 timeout（秒，默认 30，0 无限）与 interval（正秒数，默认按运行频率）。结果看 condition_met 与 status，首轮即可满足指定颜色条件。错误和取消沿用宿主通道，均不触发到期分支。

- `wait_color_change_v2{point={x=120,y=85},color={r=13,g=11,b=7},tolerance=2,direction="disappear"}` 使用屏幕物理点，返回 data.rgb。去掉 point 可用 region 代替，复用 find_color_v2，任一像素命中即存在，保留最后的 matches。appear 等待存在，disappear 等待不存在。点与区域互斥。
- `wait_screen_change_v2{reference="initial",mode="exact",threshold=1}` 比较初始帧或 previous 上一有效帧。exact 按像素哈希判同，tolerant 支持 tolerance。data.change_percent 大于零且达到 threshold（0–100）才满足。
- `wait_screen_stable_v2{duration=1,threshold=0,mode="tolerant",tolerance=3}` 固定稳定段首帧。超过 threshold 以当前帧重新计时。duration 为正秒数，data.stable_ms 返回连续有效毫秒。
- `read_progress_v2{region={x=100,y=80,width=100,height=10},color={r=0,g=255,b=0},mode="right"}` 单帧读取 data.progress_percent。area 为面积，right、left、down、up 是从相反边缘开始的填充方向。比较示例 `if bar.data.progress_percent >= 37 then return true end`。

## 第三阶段多目标与动作属性

find_targets_v2(ids) 一次查全，priority_target_v2(ids) 首中短路。find_positions_v2(id, multi_orb) 和 next_positions_v2(next_page) 查同一快照。find_relative_v2(anchor,id,index,origin,dx,dy,width,height) 使用 center 或 top_left。drag_targets_v2(a,b,i,j,dx,dy,ex,ey,seconds) 两端序号从 1 起。click、click_at 和 click_target_v2 末尾可传 hold_ms，目标点击在按钮后依次为 hold_ms、clicks。mouse_down(button)、mouse_up(button) 只作用于本执行。save_png(image) 仅用本次授权。get_mouse_position 保持双返回值，pointer_mode() 返回 foreground 或 background。

find_first_target_v2(id) 只取首项，不推断总数。wait_random(step_delay_v2()) 使用本次脚本快照内的延时范围，以秒返回两个端点，禁用时均为 0。输入仍由宿主策略延时。

一次查全和等待全部逐项求值。等待任一在当轮首中后返回，未求值项只写入 data.skipped。优先尝试只查一次，首中序号 data.selected_index 从 1 开始。按条件分支时，等待看 condition_met，优先尝试看 found，分页先检查 data.complete 再比较 data.total。截图传给子脚本的 object 参数可用 `call_script(id,{image=r.data.image})`，子脚本用 `ocr_v2(args.image)`，由调用方在使用结束后释放。

## 数据与系统工具 111–117

- wall_time_v2(zone,kind[,start,end])。zone 为 local 或 utc。kind 为 date、time、datetime（ISO，含偏移）、s 或 ms（Unix 整秒或毫秒）。between 比较当前时刻，两个端点均为 HH:MM:SS（起点较晚则跨日）或 YYYY-MM-DD（有序），两端包含。只读墙钟，不提供 os。
- parse_json_v2(text[,path]) 返回值和存在标志。path 为 JSON 数组文本，例如 ["订单",1,"金额"]，字符串为对象键，数组下标从 1 开始。空路径取根。缺项返回 json_null,false，显式 null 返回 json_null,true。非法输入直接报错。大整数须用字符串表示。
- variable_v2(scope,key,op[,value,expected_revision]) 返回副本 {present,value,revision,request_id,type}。scope 为 execution、session、persistent，手写调用 persistent 即显式选择当前数据根。局部沿用 Lua local。read 首读缺项修订 0，set 和 delete 必传所读修订（删除值填 json_null），add 原子加安全整数，缺项从 0 开始。删除后再建用删除后的修订。冲突先读最新修订再决定。写入结果不明按原 request_id 和修订读回核对，不自动重发。
- execution 仅同一根的各轮与子调用可见，session 可跨根、跨脚本，随引擎换代清空。父子 VM 只传 JSON 副本。读回对象的本地修改需另行 set 才能生效。present 区分缺项和显式 json_null。冲突时 pcall 返回 false 和错误表，code 为 CONFLICT，details.revision 是冲突时的当前修订。旧值和修订不变，不自动重试。
- 保存位置把 get_mouse_position() 与 pointer_mode() 存为本次调用的命名变量。恢复要求同模式，再走 move_to。相对移动可按直线位移除以每秒像素数，结果向上取整到毫秒，零位移跳过，超过 5 秒拒绝。
