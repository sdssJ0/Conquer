# 界面字体

当前深墨 HUD 在 [ui_theme.tres](../themes/ui_theme.tres) 中配置字体和回退顺序。数字与西文使用 Patrick Hand，中文标题和按钮优先回退到霞鹜漫黑，中文正文和悬浮说明优先回退到霞鹜文楷 Lite。另一款中文字体作为各自的第二回退。

| 目录 | 字体来源与用途 |
| --- | --- |
| `patrick-hand/` | [Google Fonts](https://github.com/google/fonts/tree/main/ofl/patrickhand)，界面数字和西文 |
| `marker-gothic/` | [霞鹜漫黑 v1.013](https://github.com/lxgw/LxgwMarkerGothic/releases)，使用上传包中的 Regular |
| `wenkai-lite/` | [霞鹜文楷 Lite](https://github.com/lxgw/LxgwWenKai-Lite)，正文 |
| `wenkai/` | [霞鹜文楷 v1.530](https://github.com/lxgw/LxgwWenKai/releases)，保留上传包中的完整版 Regular |
| `zhenkai/` | [霞鹜臻楷](https://github.com/lxgw/LxgwZhenKai)，保留上传的 Slab GB Regular |
| `yozai/` | [悠哉字体](https://github.com/lxgw/yozai-font)，保留上传的 Light 与 Regular |

每个目录中的 `OFL.txt` 保存该字体的版权声明及 SIL Open Font License 1.1 全文。发布时，随发行包附上所分发字体对应的授权文件。若导出只包含场景依赖，可将授权文件单独放在发行包的文档目录。
