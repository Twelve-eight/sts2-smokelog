# 回归测试

三个曾经真实坏过的机制，现在由 SmokeLog 在游戏内自动检查，每次跑局产出 `checkpoint` 行。

## 检查项

| id | 检查 | 曾经的故障 |
|---|---|---|
| `regression.delegate.chain` | 被委派的牌最终被引擎自动打出 | 回合末驱动整体缺失，委派牌永不结算 |
| `regression.shell` | 每层外壳三选一屏幕**实际弹出** | 屏幕在战斗中被打开，被战斗取消令牌杀掉，遗物永远选不了 |
| `regression.migration.token_cap` | `ClawdTokens.Max` 不得仍是旧值 30 | 迁移读精确旧值，坏掉会静默保持 30 |

## 为什么是"在游戏内"而不是单元测试

这三项都依赖引擎运行时状态（回合末派发顺序、房间进入时序、存档加载），
脱离游戏无法构造。SmokeLog 用 postfix 观察，**不改变任何行为**。

## 怎么跑

```bash
# 构建 + 部署 + 报告最近一次会话的判定
bash tools/build-and-verify.sh

# 只判定（指定会话文件）
python tools/regression-check.py <session.jsonl>

# 判定最近的会话
python tools/regression-check.py --dir 'G:\omp works\.tmp\smokelog'
```

退出码：`0` = 已执行的检查全过；`1` = 至少一项失败；`2` = 本次会话未触发任何检查。

## "未触发"与"通过"的区别

检查只在对应机制**实际被触发**时产生行：

- `regression.delegate.chain` 需要打出一张委派牌，并等到它被自动打出
- `regression.shell` 需要走到该层第一个非先古房间
- `regression.migration.token_cap` 需要进入一次战斗

所以 `SKIP` 是**信息**，不是通过。要覆盖全部三项，需一局打到 Act 1 首个非先古房间
且牌组里有委派牌（外壳拾起时会加一张，见裁决 §14）。

## 已知局限

- 委派链检查按**卡牌 entry 名**匹配委派来源（`CLAWD-DELEGATE` / `LONG_TASK` / `OUTSOURCE` /
  `ROUTE` / `FORCED_ROUTING`）。C 版没有这些卡，因此 C 版该检查恒为 SKIP。
- 迁移检查是"不得仍是 30"的不变式，不是精确值断言 —— 新档直接是 60 也算通过。
- 全部依赖 SmokeLog 自身的 JSONL 落盘；`SMOKELOG_OFF=1` 时不产生任何行。
