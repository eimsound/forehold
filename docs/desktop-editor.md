# Compose YAML 编辑器

在「项目」中打开「编辑 YAML」，或导入新项目。桌面版使用本机文件，Web 使用服务主机上的文件。[核对本地工程](project-check.md)则只用本地副本与缓存比较。

1. 核对引擎、项目目录和项目名。选择执行主机的命令行工具，按合并顺序指定 Compose 文件、环境文件和配置组。
2. 「对比更改」显示修改，按 **F7** 跳到下一处。原始配置和变量可能含凭据。
3. 「保存」会写入原文件，包括未完成的修改。若文件已在别处更改，请保留草稿并重新打开核对。「预演」调用宿主工具验证。部署请使用[项目操作](compose-actions.md)。

## Compose YAML editor

Open **Projects → Edit YAML** or import a new project. Desktop uses local files. Web edits service-host files. [Local comparison](project-check.md) checks a device copy against cached observations.

### Choose a file

Verify the engine, project directory and project name. Select the host CLI, Compose files in merge order, environment files and profiles. Check relative paths and build contexts from the execution host.

### Check and save

Use **Compare changes** and **F7** to review edits. Raw configuration and variables can contain credentials. **Save** writes the source file even when edits are unfinished. If it changed elsewhere, keep a copy of your edits and reopen it to compare. **Dry Run** delegates validation to the host CLI. Use [project actions](compose-actions.md) to deploy.
