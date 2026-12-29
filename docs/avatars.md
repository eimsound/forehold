# Kubernetes aliases and avatars

Open **Settings → Connections** and choose **Edit connection** beside a Kubernetes connection. You can also open the menu beside the cluster name. The preview updates as you type an alias or choose an avatar.

- **Automatic** uses the first letters of the first two words, or the first two characters of a single word. A name beginning with a Han character uses that character alone.
- **Built-in icon** offers ten choices.
- **Local image** opens a file picker. Choose a still PNG, JPEG or WebP supported by your device. The file must be at most 2 MiB, with neither side above 4096 pixels and at most 4,194,304 pixels in total. Forehold crops the center square. SVG, animated pictures and image links are unsupported.

Clear the alias to restore the original name. Select **Automatic** to clear just the custom avatar, or **Reset name and avatar** for both. Choose **Save** to apply the preview to the connection list, rail and cluster page. **Cancel** discards changes.

Saving display changes keeps active sessions and forwards running and leaves kubeconfig unchanged.

An alias or avatar can be shared by several connections. Open **Connection details** at the lower left to check the context, server, user and fingerprint. Kubernetes connections no longer show a production badge.

Desktop remembers each connection's preferences. In Web, all workspaces in one browser tab share the same preferences until reload or sign-out. Pictures stay on your device. Forehold keeps only a thumbnail up to 128 × 128 pixels and never reopens the original. If thumbnails fill the 8 MiB allowance, switch another picture to Automatic and save first.

# Kubernetes 别名和头像

在「设置 → 连接」中编辑 Kubernetes 连接，也可以从集群名称旁的菜单进入。输入别名或选择头像时，预览会同步更新。

- 「自动」取前两个词的首字符，单个词取前两个字符。以汉字开头的名称只取首字。
- 「内置图标」提供十种选择。
- 「本地图片」打开文件选择器。请选择设备支持的 PNG、JPEG 或 WebP 静态图片，文件最大 2 MiB，单边不超过 4096 像素，总计不超过 4,194,304 像素。图片会居中裁成正方形。不支持 SVG、动图或图片链接。

清空别名可恢复原名。切换到「自动」可单独清除自定义头像，也可点击「重置名称和头像」同时恢复两项。点击「保存」后，连接列表、左侧栏和集群页面会同步更新。「取消」会放弃修改。

保存名称或头像不会中断会话或转发，kubeconfig 保持不变。

多个连接可以使用同一个别名或头像。点击左下角的「连接信息」，核对上下文、服务器、用户和指纹。Kubernetes 连接不再显示生产环境标记。

桌面版按连接记住偏好。网页版中，同一浏览器标签页里的工作区共享这些偏好，刷新页面或退出登录后即清除。图片不会上传，只保留最大 128 × 128 像素的缩略图，之后不会重新打开原图。如果缩略图已占满 8 MiB，请先将其他连接的图片切换到「自动」并保存。
