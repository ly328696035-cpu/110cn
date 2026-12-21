# 110CN GM 公网入口

此目录保留 110CN 独立部署所用的模板。页面位于 /gm110/，只对外监听 HTTPS 443。登录器、游戏端口、7080 的防护及游戏内聊天权限不依赖这里的配置。旧版安装器见 [GM HTTPS 入口](../GM-PUBLIC.md)。

## 服务和授权

- 物品索引由 start-gm.sh catalog 在独立进程中从当前游戏资源导出。替换 PVF 或解码资源后重新生成索引。部署时把脚本安装到 /etc/dnf110-gm/start，脚本和 cloud.env 只允许服务所需的账号访问。
- dnf110-gm.service 只监听 127.0.0.1:17871，使用与游戏进程相同的系统账号、根目录和临时目录命名空间。角色详情及操作都由游戏进程校验授权。管理网页的状态接口只能证明 Web 进程读取了运营配置。
- 先核实游戏配置、进程身份、空服及无待处理发放，再备份程序和数据库。游戏进程在启动时读取 SERVE100_NEXT_Gameplay__OperatorGmEnabled，需为 true。保持 GmAccounts 和游戏网关原有权限。服务端没有启用运营策略时，角色查询会被拒绝。
- dnf110-gm-public.service 使用独立 Nginx，要求 auth_request 和 sub_filter 模块。auth.conf.in 允许 110CN 管理台需要的接口，阻断跨源请求，保留原业务会话校验。仅当游戏权限、数据核对及只读验证全部通过，才允许在 /etc/dnf110-gm-public 下创建空文件 active。文件缺失时阻止业务 POST。切换后重新加载页面。
- dnf110-gm-gate.service 通过 Unix 套接字检查设备 Cookie 和登录信息。/activate/ 在浏览器中读取一次 URL 片段，立即从当前地址清除片段，再通过同源 HTTPS 提交授权。授权链接可重复用于本人设备，必须按敏感凭据保管。Cookie 有效期为 30 天，使用 Secure、HttpOnly 和 SameSite=Strict。停用旧授权时同时轮换授权链接密钥和服务端签名密钥。

## 模板与密钥

在仓库外展开 .in 文件。@@PUBLIC_IP@@ 仅接受经过验证的 IPv4，@@IP_REGEX@@ 对其中的点进行正则转义。@@LEAF_SHA256@@ 是服务器证书的 64 位小写十六进制 SHA-256，@@DEVICE_FILE@@ 是管理机上的绝对路径。公开证书必须包含对应 IP 的 SAN。证书更新后重新构建本机助手。助手只在本次 TLS 连接中核对指纹和证书有效性。

gate.py 在 /etc/dnf110-gm-gate 下运行。systemd LoadCredential 传入 key 和 verifiers 两个文件，源文件均由 root 持有，权限 0600。key 为 32 字节随机签名密钥。verifiers 各行用十六进制表示，依次为随机 16 字节盐、登录信息的 scrypt 输出、设备授权文本的 SHA-256。scrypt 输入为 Basic 凭据原始字节，N 为 16384，r 为 8，p 为 1，输出 32 字节。管理机用当前 Windows 用户的 DPAPI 加密授权文本，内容为 32 个随机字节的无填充 base64url 编码，共 43 字节。不得把密钥、授权链接、校验文件、登录凭据或玩家数据提交到仓库。

## 验收和回退

在仓库根目录运行 python CloudLauncher/Deployment/Gm110/plus-test.py，使用隔离 Edge 和合成角色验证跨位置搜索、切换选中项及等待状态。在展开后的管理机目录运行 helper-build.ps1，先执行模拟测试再生成助手。公网验收应覆盖未授权设备返回 403、错误登录返回 401、有效登录后页面和只读接口返回 200、跨源拒绝和公网证书校验。不能用线上发放或修改来验证权限。

回退先关公网入口和服务端写入标志，保留当前程序、备份与玩家数据。游戏服务的配置变动只能在空服、确认进程归属后撤回，恢复原配置并核对游戏、网关及数据库状态。
