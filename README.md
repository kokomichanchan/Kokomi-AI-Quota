<h1 align="center">扣扣米 AI 额度表</h1>

<p align="center">
<b>把你所有 AI 账号还剩多少额度、几点恢复，放在一个地方看</b><br>
Claude、Codex、Gemini、Antigravity、DeepSeek、NovelAI…… 几家、几个号都行
</p>

<p align="center">
<a href="https://github.com/kokomichanchan/Kokomi-AI-Quota/releases/latest"><b>⬇ 下载安装包（GitHub）</b></a> · <a href="https://gitee.com/kokomichan/Kokomi-AI-Quota/releases"><b>⬇ 下载安装包（Gitee 国内镜像）</b></a>
</p>

<p align="center">免费 · <a href="LICENSE">开源（GPL-3.0）</a> · Windows 10 / 11 · 数据只在你自己的电脑上</p>

![主页面、悬浮窗和任务栏额度](docs/images/main.png)

## 能看哪些平台

| 平台 | 能看到什么 | 怎么加 |
|---|---|---|
| Claude | 本周、5 小时额度，订阅档位 | 装了 Claude Code 并登录过，会自动找到 |
| Codex（ChatGPT） | 本周、5 小时额度，订阅档位 | 装了 Codex 桌面版或命令行并登录过，会自动找到 |
| Antigravity | Gemini 和 Claude/GPT 两组额度 | 装了 Antigravity 命令行（`agy`）并登录过，会自动找到 |
| Gemini 网页版 / 桌面版 | 本周、5 小时额度 | 在弹出的 Edge 窗口里自己登录一次 |
| NovelAI 官方、Takoma | V5 额度剩百分之几、约多少张、多久回满，Anlas | 填 API Token 或登录码 |
| DeepSeek | 余额、每天花了多少 | 填 API Key |
| OpenRouter、Kimi、智谱 GLM、MiniMax、硅基流动 | 余额或套餐用量 | 填 API Key |
| 中转站（New API / One API）、自定义接口 | 余额 | 填地址和 Key |

同一家有几个账号，可以一起加进来，各看各的。

### 还没实测过的部分

下面这几样是照接口文档或公开的写法做的，手头没有账号试，不保证都对：

- 第二个 Antigravity 账号的登录
- DeepSeek 以外的 API Key 平台
- NovelAI 除 Takoma 以外的中转站（NovelAI 官方和 Takoma 已经用真账号核对过）

用着不对的话请[告诉我](#反馈)。

## 主要功能

- **额度条和倒计时**：每项额度还剩多少、多久后重置。条上的竖线是「按时间匀着用，现在该剩到哪」，用快了会标「偏快」，并估一个用完的时间
- **快用完时提醒**：默认用到 90% 弹一条通知，恢复了再说一声，网页关着也会弹。多少算「快用完」可以改，也可以不要通知
- **悬浮窗**：放在桌面上一直看得到，可以拖动、靠边吸附、置顶，有 14 种样式
- **任务栏额度**：直接显示在任务栏里，每个账号一个图标加两行数字，上面是本周、下面是 5 小时
- **托盘图标**：鼠标指着它，列出全部账号还剩多少
- **运行中 / 等你回话**：Claude、Codex 在这台电脑上干活时有绿点，停下来等你回答时变黄点
- **token 统计**：读本机的记录，按天、按模型、按项目看用了多少 token，折算成美元是多少，还有每个模型的响应速度
- **DeepSeek 账单**：在官网用量页点「导出」，下载好会自动导进来，以前的花费也能补上
- **隐藏账号**：截图前点一下，主页面上的邮箱、Key 尾号和账号名都会换掉
- **被限流会自动放慢**：平台说查得太勤，就全部一起放慢，顺利几轮后再慢慢加快
- **第一次打开自动找**：电脑上已经登录的 AI 工具和订阅会自动加进来；找到的 API 只列出来，你点了才加

## 看几张图

**悬浮窗的 14 种样式**

![悬浮窗的 14 种样式](docs/images/widget-styles.png)

**任务栏额度**：上面一行是本周，下面一行是 5 小时；快用完时变黄、变红

![任务栏额度](docs/images/taskbar.png)

**消耗统计**：每天花了多少、钱花在哪、什么时候用得最多

![消耗统计](docs/images/stats.png)

**DeepSeek 花费、NovelAI 和 Takoma 的额度**

![DeepSeek、Takoma 和 NovelAI 的卡片](docs/images/cards.png)

**隐藏账号**：左边是平时，右边是点了以后

![隐藏账号前后对比](docs/images/hide-accounts.png)

## 下载安装

1. 到 [GitHub](https://github.com/kokomichanchan/Kokomi-AI-Quota/releases/latest) 或 [Gitee](https://gitee.com/kokomichan/Kokomi-AI-Quota/releases)（国内用这个）下载 `Kokomi-AI-Quota-Setup-v版本号.exe`。
2. 双击安装。安装包只有 1 MB 多，用的都是 Windows 10 / 11 自带的东西，不用另外装什么。
3. Windows 弹出「已保护你的电脑」时，点「更多信息」→「仍要运行」。这是因为程序没有购买数字签名，Windows 不认识它。

装好后默认开机自己启动，只开后台、悬浮窗和任务栏额度，不弹网页。不想要的话，在「设置」→「常驻显示」里分别关掉。

## 自动更新

有新版时会在后台下载，等你没在用的时候换上；换不成会自动退回原来的版本。国内先从 Gitee 下载，别处先从 GitHub 下载，一个连不上就换另一个。在「帮助」→「关于」里可以改成只提醒，或者关掉。

## 隐私

- 不用注册，也没有我的服务器。查额度是你的电脑直接问各家平台。
- 除了查额度，只会联网下载公开的模型价目表、检查更新，以及加了 Codex 时从 tibosay.com 看临时重置的消息，三样都能关，请求里不带你的账号信息。
- 统计 token 时只取数字、模型名、项目名和时间，**不保存对话内容**。
- 不读取 Claude、Codex、Antigravity 的登录令牌，用的是它们自带的查询命令。
- 账号设置和统计都存在 `%USERPROFILE%\.ai-quota`。**API Key 和登录码没有加密**，别把这个文件夹发给别人。
- 「隐藏账号」只管主页面。悬浮窗和托盘照常显示你起的账号名，截图时留意一下。

## 常见问题

**Claude 显示「暂时没给出额度数据」？**
Claude 的查询接口限流很严。程序会先保留上次的数字，到了它要求的时间再查。如果还开着别的查额度的软件，会更容易被限流，建议只留一个。如果写的是「登录失效了」，点卡片上的「登录」重新登一次就好。

**查额度会消耗额度吗？**
不会。查 Claude 用的是官方 `claude` 命令自带的额度查询，不消耗 token；NovelAI 只查账号信息，不出图。

**网页版和手机上用掉的，统计里有吗？**
额度条里有，因为那是平台给的总数。token 统计里没有，它只读这台电脑上的记录。几台电脑的统计可以通过同一个网盘文件夹合在一起，在「设置」里填。

**折算出来的美元是我要付的钱吗？**
不是。那是按 API 单价估算的，订阅用户不按这个付钱，只是看看用掉了多少。

**加 Gemini 有风险吗？**
Google 没有给查询接口，程序是在后台打开你的用量页读数字，不是官方途径。Google 可能会要求重新登录，也不能排除账号被风控。介意的话可以不加 Gemini，不影响别的。

**怎么完全退出？**
右键悬浮窗或托盘图标，点「退出整个工具」。只关网页的话，后台还在继续记录。

更细的说明在[使用说明](docs/使用说明.md)里，每版改了什么看[更新内容](docs/更新内容.md)。

## 反馈

- QQ：**3790172438**，加好友时备注「扣扣米额度表」
- 也可以在 [Issues](https://github.com/kokomichanchan/Kokomi-AI-Quota/issues) 里提。截图前记得点「隐藏账号」

## 许可

[GPL-3.0](LICENSE)。图标和介绍图里的扣扣米形象版权归原作者，各家平台的图标归各自公司，都不在开源授权范围内。

## 致谢

- [OpenTokenUsage](https://github.com/poweruserz/OpenTokenUsage)（MIT）：把额度放进任务栏、判断「运行中 / 等你回话」的办法参考了它
- [LiteLLM](https://github.com/BerriAI/litellm)：折算美元用的是它公开的模型价目表
- [tibosay.com](https://tibosay.com)：Codex 临时重置的消息来自它公开的接口。它是爱好者做的，和 OpenAI 没有关系
- 开发者：kokomichanchan（作者）、Claude（Anthropic 的 AI，参与编写和审查代码、文档）

> 截图里的账号、邮箱和数字都是演示用的，不是真的。
