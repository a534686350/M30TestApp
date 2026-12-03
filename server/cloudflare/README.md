# M30 总控制台 · Cloudflare 免费版

不用买服务器。Cloudflare 免费额度：**每天 10 万次请求、D1 每天 10 万行写入、5 GB 存储**。
按 5 秒上报一次算，一台设备一天 17280 次，三台设备也才 5 万次，用不满。

程序端**一行代码都不用改** —— 上报协议跟原来的 `station_hub.py` 一致。

---

## 一、部署（网页操作，不用装任何工具）

### 1. 建 D1 数据库

1. 打开 <https://dash.cloudflare.com/>，注册/登录（免费，不用信用卡）
2. 左侧 **Storage & Databases → D1 SQL Database → Create**
3. 名字填 `m30-hub`，区域选 **Asia Pacific**，创建
4. 进去点 **Console**，把本目录 `schema.sql` 全文粘进去执行

### 2. 建 Worker

1. 左侧 **Workers & Pages → Create → Worker**，名字填 `m30-hub`
2. 点 **Edit code**，把本目录 `worker.js` 全文覆盖进去，**Deploy**
3. 记下地址，形如 `https://m30-hub.你的账号.workers.dev`

### 3. 绑定数据库

Worker 页面 → **Settings → Bindings → Add → D1 database**

| 项 | 值 |
|---|---|
| Variable name | `DB`（必须一字不差） |
| D1 database | `m30-hub` |

### 4. 设上报令牌

**Settings → Variables and Secrets → Add**

| 项 | 值 |
|---|---|
| Type | **Secret** |
| Name | `HUB_TOKEN` |
| Value | 自己定一串，例如 `lzJq06lbJrVT9MZQ8kv3GOAd` |

保存后 **Deployments → 重新 Deploy** 一次让绑定生效。

---

## 二、程序端配置

配置页 → **系统设置 → 上报设备 ID**（管理员解锁后改）：

| 项 | 填什么 |
|---|---|
| 上报地址 | `https://m30-hub.你的账号.workers.dev`（**末尾不要带 `/`**） |
| 上报令牌 | 跟上面 `HUB_TOKEN` 一模一样 |
| 站点标识 | 每台机器不一样，例如 `LINE1-01` |
| 启用上报 | 勾上 |

也可以用命令行版（装了 Node.js 的话）：

```bash
npm i -g wrangler
cd server/cloudflare
wrangler login
wrangler d1 create m30-hub            # 输出里的 database_id 填进 wrangler.toml
wrangler d1 execute m30-hub --remote --file=./schema.sql
wrangler deploy
wrangler secret put HUB_TOKEN
```

---

## 三、看板

| 地址 | 内容 |
|---|---|
| `https://m30-hub.xxx.workers.dev/` | 所有设备的卡片（5 秒自动刷新） |
| `https://m30-hub.xxx.workers.dev/s/<站点标识>` | 单台设备的工位明细 + 指标 |
| `https://m30-hub.xxx.workers.dev/api/stations` | 原始 JSON |

看板没有登录页 —— 靠地址不好猜来保密。要更严就把 Worker 加一个访问密码，
或者用 Cloudflare Access（免费 50 用户）挡一层。

---

## 四、和旧版 `station_hub.py` 的差别

| 功能 | station_hub.py | 本版 Worker |
|---|---|---|
| 实时看板 | ✅ | ✅ |
| 工位明细 / 指标 | ✅ | ✅ |
| 历史心跳曲线 | ✅ | ❌（只保留最新状态） |
| CSV 导出 | ✅ | ❌ |
| Release 下载页 | ✅ | ❌ |
| 登录 | ✅ | ❌ |
| 成本 | 要一台服务器 | 免费 |

只保留「实时看车间」这件事。要完整历史/导出，还是内网跑 `station_hub.py`。

---

## 五、国内访问慢怎么办

`*.workers.dev` 在国内部分网络会慢或连不上。两个办法：

1. **绑自有域名**：Cloudflare 免费版支持自定义域，走 Cloudflare CDN，通常比 workers.dev 稳。
2. **走内网**：现场局域网里随便一台电脑跑 `server/station_hub.py`（`python station_hub.py` 即可，
   零依赖），其它机器地址填 `http://192.168.x.x:8080`。完全免费、最快，只是外网看不到。

程序的上报地址是**每台机器各自配的**，可以一部分走内网、一部分走云。
