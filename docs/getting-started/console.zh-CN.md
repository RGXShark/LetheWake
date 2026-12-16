# 控制台导览

[LetheWake](../../README.zh-CN.md) · [English](console.md)

下面几张截图使用同一组模拟数据，点击图片可以查看原图。

| 同步管道 | 分区巡检 |
| :---: | :---: |
| [![同步管道列表，显示 6 条 Oracle 和 MySQL 管道的写入行数、执行状态和巡检结果](../screenshots/pipelines.jpg)](../screenshots/pipelines.jpg) | [![工单表的巡检记录，12 月 11 日相差 47 行，12 月 10 日已补数待复核](../screenshots/inspections.jpg)](../screenshots/inspections.jpg) |

| 宽表视图 | SVG 视觉元素库 |
| :---: | :---: |
| [![工单生产明细宽表的两张上游表、巡检状态和结果样本](../screenshots/wide-table.jpg)](../screenshots/wide-table.jpg) | [![控制台使用的品牌字标、任务状态、分区和数据同步图标](../screenshots/visuals.jpg)](../screenshots/visuals.jpg) |

1. 在**运行总览**中选择一张表，查看源端、Doris 和下游宽表的关系，按日期查看两边的行数和校验结果。
2. 在**同步管道**中添加或编辑表配置，查看源表结构、样本和建议的 Doris 建表语句。
3. 对选中的表执行全量、增量或只读巡检。发现差异时，先核对目标表和日期，再决定是否对当天补数。
4. 在**宽表视图**中查看上游表和 SQL，部署、刷新物化视图，或执行已经配置好的 Doris 脚本。
5. 从右上角打开任务、日志和配置，查看执行进度、取消任务、检查守护进程当前使用的配置版本。
6. 从页脚打开 [SVG 视觉元素库](http://127.0.0.1:5080/visuals.html)，按用途查找和下载控制台使用的图标。图标、链路和分区图分别见 [symbols.svg](../../src/LetheWake.Host.Web/wwwroot/symbols.svg)、[visuals.js](../../src/LetheWake.Host.Web/wwwroot/visuals.js) 和 [visuals.css](../../src/LetheWake.Host.Web/wwwroot/visuals.css)。

控制台支持中文和英文，可以切换浅色和深色主题。页面资源随程序一起提供。**打开总览和查看管道列表不需要连接业务库。** 连接检测、读取表结构和样本、预览宽表结果以及执行同步时，程序会访问对应的数据库。
