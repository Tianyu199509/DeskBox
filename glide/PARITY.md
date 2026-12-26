# Glide Rust 0.4.0 — карта переноса DeskBox 1.6.5

Glide Rust — независимая неофициальная версия для Windows. Панели, инструменты и среда виджетов реализованы на Rust. **Полное соответствие DeskBox 1.6.5 пока не подтверждено.**

Срез реализации и проверок за 26–27 декабря 2026 года. Эталон для сверки — [DeskBox 1.6.5, `b0adc5e` от 23 декабря 2026 года][upstream]. В первом столбце таблиц ссылки ведут к [исходникам][services] и [тестам DeskBox][tests] этой ревизии. В остальных столбцах приведены модули и тесты Glide Rust. Сценарии оригинала сверялись по коду, без запуска .NET.

Исходный проект и шаблоны © 2026 Tianyu Zhu (朱天雨). Лицензия производной версии — [GPL-3.0-only](../LICENSE). См. [условия использования](../LICENSING.md), [изменения шаблонов](assets/widgets/NOTICE.md) и [уведомления о зависимостях](THIRD-PARTY-NOTICES.txt). Glide Rust использует собственное название и не обращается к официальным службам DeskBox.

## Где искать функции

[Реестр DeskBox][registry] разрешает создание девяти типов окон. Их перечень описан в [WidgetKindCoverageTests][kinds]. В Glide файловые панели находятся отдельно от [инструментов](src/widgets.rs). Календарь можно открыть в собственном окне. [Дополнительные экземпляры](src/instances.rs) предусмотрены для задач, календаря, погоды, Студии и раздела «Сегодня».

| DeskBox 1.6.5 | Что есть в Glide Rust | Граница проверки |
|---|---|---|
| [File][FileStackPopoverAndGroupDropRoutingTests] | [Панели](src/workspace.rs), [группы](src/groups.rs), [вкладки и стопки](src/files.rs), сортировка, перенос между панелями, просмотр и [правила организации](src/organize.rs). | На временных файлах проверялись операции, конфликты и отмена. Перетаскивание из разных приложений Windows и системные меню требуют отдельной проверки. |
| [Todo][TodoNaturalScheduleTests] | [Задачи](src/extras/tasks.rs), [распознавание сроков](src/extras/natural.rs), повторения, фильтры, [групповые изменения](src/extras/tasks/batch.rs) и экспорт. | Проверялись примеры сроков и изменения списков. Полный набор фраз и доставка уведомлений средствами Windows не подтверждены. |
| [QuickCapture][QuickCaptureServiceTests] | [Заметки](src/extras/notes.rs), форматирование, вложения и [обмен с Markdown](src/extras/notes/mirror.rs). | При конфликте двух правок в тестовой папке сохранились обе версии. Обмен с внешним редактором не проверялся. |
| [Glance][GlanceCalendarDayChangeAndDecorationTests] | [«Сегодня»](src/glance.rs), часы, фото, календарь, дополнительные даты, праздники и [повестка дня](src/glance/agenda.rs). | Проверялись контрольные даты и расчёт сетки. Солнечные периоды китайского календаря вычисляются приближённо. Дополнительные даты подписаны по-русски. |
| [Weather][WeatherReliabilityTests] | [Погода](src/weather.rs), выбор городов, локальный снимок, почасовой и дневной прогноз, [выдача виджету](src/weather/widget.rs) с разрешения. | Разбор ответов и смена суток проверялись на примерах. Доступность провайдеров и точность прогноза не проверялись. |
| [Music][MusicTimelineExtrapolationTests] | [Управление плеерами Windows](src/extras/music.rs), обложка, шкала времени, [текст из файла](src/extras/music/lyrics.rs), [спектр](src/extras/spectrum.rs). | Применялись тестовые метки времени, изображения и числовые сигналы. [Поиск по локальным папкам](src/extras/music/local.rs) включается через [меню плеера](src/extras/music/view.rs). Синхронизация и захват звука на реальных данных не проверялись. |
| [Clipboard][ClipboardPrivacyAndConcurrencyTests] | [История](src/extras/clips.rs), закрепление, очередь вставки и отдельное [хранилище с защитой Windows DPAPI](src/extras/clips/vault.rs). | Сохранение истории нужно включить вручную. Проверена очередь на примерах. Вставка в сторонние окна и распознавание текста на реальных изображениях не проверены. |
| [Search][SearchWidgetViewModelTests] | [Поиск](src/search.rs), быстрая палитра, [фильтры](src/find/syntax.rs), категории, калькулятор и дополнительный источник Everything. | Проверялись запросы и сортировка на вымышленных данных. Внешний индекс и запуск браузера не проверялись. Закреплённое окно см. в пункте 05. |
| [Custom][CustomWidgetScriptEngineTests] | [Студия](src/studio.rs), визуальные компоненты, таблицы, [импорт и экспорт](src/studio/package.rs) JSON и `.dbxwidget`, [источники данных](src/studio/inputs.rs) и JavaScript. | На локальных сценариях проверены разбор пакетов и часть действий. Ограничения движка и внешних связей описаны ниже. |

### Перенос данных и системные функции

- В главном окне откройте «Настройки» → «Панели». Команда «Импорт раскладки DeskBox…» строит [предпросмотр смешанных групп](src/migration/mixed.rs). Поддержаны папки, задачи, заметки, поиск, часы и пустые карточки погоды. Перед применением показан список пропусков, [сохраняется снимок](src/workspace.rs). История буфера, код пользовательских виджетов, сеансы плееров и разрешения этим способом не переносятся.
- [Фоновое чтение](src/import_job.rs) предусмотрено также для команд [«Панели DeskBox…»](src/model.rs) и [«Задачи и заметки…»](src/migration.rs). Выберите файл или папку, дождитесь готовности и нажмите «Просмотреть». Для применения нужно отдельное подтверждение. Отмена отбрасывает результат, даже если Windows ещё читает файл. Панели по умолчанию добавляются к текущим. Для замены предусмотрена отдельная отметка.
- Сценарии [WidgetLayoutStoreTests.cs][WidgetLayoutStoreTests] сопоставлены с [проверками импорта](src/migration/mixed_tests.rs). [Тесты групп](src/groups.rs) охватывают порядок вкладок и активного участника. На временных данных проверены все три варианта до подтверждения, отмена отложенного ответа, истечение срока просмотра, смена профиля и отказ от подмены уже открытого диалога. Работа системного диалога выбора и перенос действующего профиля DeskBox целиком не проверены.
- В [отдельном окне настроек](src/settings/remote.rs) команды «Импорт DeskBox и папки» и «Резервные копии» открывают соответствующие разделы [главного окна](src/settings.rs). В [тестовом окне](src/settings/remote/window_tests.rs) проверены обе кнопки и сохранение черновика. Для [обмена между окнами](src/settings/remote/pipe.rs) проверены ограничение очереди и остановка записи при обрыве связи. Работа двух реальных окон при долгой задержке ответа требует отдельной проверки.
- [Сочетания клавиш](src/hotkeys.rs), [диагностика](src/diagnostics.rs), [установка, выбор сборки и откат](src/maintenance.rs) относятся к Glide Rust. Проверялись правила назначения клавиш, состав отчёта и переключение тестовых сборок. Реальная установка, обновление и конфликты сочетаний с другими приложениями требуют отдельной проверки.

### Студия и средства авторов

В [галерее](src/studio/gallery.rs) есть русские адаптации 14 [шаблонов DeskBox][templates]. 26 и 27 декабря 2026 года на исходных пакетах прошли два отдельных теста. Они используют вымышленные данные.

- [`reference_manifests_and_rendering`](src/studio/reference.rs) открывает пакеты в предпросмотре и отрисовывает их в двух темах. Проверка обнаруживает ошибки загрузки и отрисовки. Снимки с WinUI попиксельно не сравнивались.
- [`local_widget_templates`](src/studio/script/upstream.rs) проверяет 11 сценариев `logic.js` и три шаблона без JavaScript. В `ai-inbox` подставляется текст из 12 000 русских букв, затем проверяются подготовка задания, отмена, ошибка и успешный ответ. Файлы пользователя и внешняя модель в тесте не участвуют.

[Движок Boa](src/studio/worker.rs) запускает разрешённый сценарий в отдельном процессе с ограничениями времени и памяти. Динамическая компиляция кода и импорт внешних модулей заблокированы. [Контекст виджета](src/studio/worker/context.rs) предоставляет данные и команды. Прямого доступа из сценария к ОС, файлам, сети и ключам нет. Для доступа к задачам, погоде и буферу Студия [запрашивает разрешения](src/studio/host.rs). Для внешнего ИИ предусмотрен [предпросмотр отправляемого задания](src/studio/api.rs). [Локальной модели](src/studio/inference.rs) виджет тоже передаёт запрос только после подтверждения.

Для системного монитора [источники данных](src/studio/sources.rs) рассчитывают загрузку процессора, использование памяти, скорость сети и сведения о доступных дисках. [Проверки на синтетических счётчиках](src/studio/sources/monitor_tests.rs) охватывают переподключение, сброс накопительных значений и приостановку. Точность на реальном оборудовании не проверена.

[CLI и MCP](src/bridge.rs) поддерживают схему, шаблоны, проверку, диагностику, предпросмотр и экспорт. Изменения действующих виджетов и доступ к [заметкам и задачам](src/studio/personal.rs) проходят [локальное согласование](src/studio/consent.rs). Ориентиры — [`CustomWidgetStudioAiAndMcpTests.cs`][CustomWidgetStudioAiAndMcpTests] и [`PersonalMcpTests.cs`][PersonalMcpTests]. Проверены запросы с тестовыми данными. Совместимость всех команд со сторонними клиентами, ответы реальных моделей и полное совпадение поведения сценариев не подтверждены.

## Десять сценариев, требующих отдельной проверки

Результаты относятся к локальным примерам 27 декабря 2026 года. Состав копий проверялся до отправки на сервер. Прошли [проверки выборочного восстановления](src/backup/scope/regression.rs) для неизвестных полей, пустых разделов, дублей записей, совпадающих меток вложений и правок после предпросмотра.

| Сценарий DeskBox | Что делает Glide Rust | Что проверять дальше |
|---|---|---|
| **01. [Состав WebDAV][CloudBackupDomains]** | [Выбор разделов](src/backup/scope.rs) применяется к ручной отправке и [расписанию](src/transfer.rs). Можно выбрать задачи, заметки, Студию и отдельно оформление. Раскладка ПК и история поиска в отправку не попадают. | Тест с метками подтвердил выбор разделов. Для журналов задан [список допустимых полей](src/backup/scope/cloud.rs). Сервер видит тексты и содержимое выбранных виджетов. Реальные отправки по расписанию не проверялись. |
| **02. [Сохранность окон][WidgetLayoutStoreTests]** | [Проверка дополнительных окон](src/instances.rs) отклоняет больше 24 записей, повтор номера и повреждённые записи до применения раскладки. | [Тесты модели](src/model.rs) подтвердили сохранение 24 окон при смене темы, отклонение раскладки из 25 окон и сохранность отклонённого файла. Перенос произвольных новых полей будущих форматов не подтверждён. |
| **03. [Отмена восстановления ZIP][DeskBoxDataBackupService]** | [Вложения](src/archive.rs) распаковываются после подтверждения во временную папку с меткой зоны Windows. [Окно восстановления](src/workspace.rs) сохраняет папку только после записи раскладки. | Тест подтвердил удаление временной папки при отказе от сохранения. Требуют проверки отмена через интерфейс, занятый файл и отказ записи. |
| **04. [Слияние и снимки][CloudBackupScopedTests]** | [Предпросмотр](src/backup/scope/review.rs) показывает различия. [Выборочное восстановление](src/backup/scope.rs) сверяет выбранные записи перед применением. При объединении сохраняются разные версии задач и заметок. Если идентификатор виджета совпал, остаётся местный вариант. [Копирование](src/backup.rs) предусматривает страховочный снимок и сверку байтов после загрузки на сервер. | Повторное слияние проверялось на облачном JSON. Повторный импорт ZIP с вложениями может дать дубли из-за разных путей. Прерванная загрузка на сервере не проверена. |
| **05. [Постоянный поиск][SearchWidgetContentProvider]** | [Закреплённый поиск](src/search/pinned.rs) имеет своё поле и выбор строки, скрывает выдачу до наведения и может передать запрос в палитру. | На событиях egui проверены скрытие выдачи, передача в палитру и очистка по Esc после расчёта. Если фокус в другом поле, черновик поиска сохраняется. Нужно подтвердить фокус в группе и положение окна после перезапуска Windows. |
| **06. [Корзина][CustomWidgetRecycleBinService]** | [Карточка](src/studio/bin_ui.rs) открывает корзину. С отдельного разрешения на сеанс [адаптер Windows](src/studio/native_bin.rs) читает только число объектов. | Счётчик проверялся на [подставных ответах Windows](src/studio/native_bin/tests.rs). Перенос и возврат есть только в [модели](src/studio/recycle.rs) с [тестовыми данными](src/studio/recycle/tests.rs). Действия с файлами системной корзины недоступны. [Обычное перетаскивание](src/files/drops.rs) сохраняет источник. |
| **07. [Мониторы и рабочий стол][DisplayPlacementResolver]**, [порядок после Win+D][show] | [Панель](src/displays/placement.rs) может следовать за главным экраном или быть привязана к одному дисплею. [Слой рабочего стола](src/desktop/layer.rs) отслеживает [порядок окон Glide](src/desktop/order.rs) и пытается восстановить его без активации. | В [модели экранов](src/displays/binding_tests.rs) проверены исчезновение и возврат дисплея. Для порядка окон есть [тестовая модель](src/desktop/layer_tests.rs). Реальные подключения, смена масштаба, порядок и фокус после нескольких Win+D не проверялись. |
| **08. [Положение значков][DesktopIconPositionService]** | [Организатор](src/organize.rs) записывает [позиции значков](src/organize/positions.rs) для успешных перемещений и пытается вернуть их после отмены. Копирование и включённое автоупорядочивание исключены. | Конфликты имён, смена экрана и ручное перемещение проверялись на модели. После сбоя между переносом и записью позиция может потеряться. Реальный возврат значка в Проводнике не проверен. |
| **09. [Напоминания][TodoNotificationActivationRouter]** | [Внутри Glide](src/extras/tasks/reminders.rs) можно завершить задачу или отложить напоминание. [Уведомления Windows](src/activation.rs) включаются на сеанс. Первая строка задачи может быть видна на экране блокировки. Кнопки действуют, пока открыто исходное напоминание. | На примерах проверены состав уведомления, выбор задачи в отдельном окне, повторное нажатие, отказ от разрешения и перенос на следующее утро. Доставка системой не проверена. Активация закрытого Glide не поддерживается. |
| **10. [Просмотр файлов][PowerToysPeekPreviewService]** | [Встроенный просмотр](src/files/preview.rs) дополняют [QuickLook и Peek](src/files/quicklook.rs). Peek включается на сеанс. При его недоступности предусмотрен встроенный просмотр. | На [тестовом адаптере Peek](src/files/quicklook/peek_tests.rs) проверены переключение и отказ при неподходящей версии. Взаимодействие с установленными программами требует отдельной проверки. |

[Лимит локальных снимков](src/backup/retention.rs) действует с момента включения учёта. Старые файлы, закреплённые даты и страховочные копии не расходуют лимит. Для переноса лишних снимков в архив и для их возврата нужно подтверждение. Ограничение числа файлов на сервере WebDAV этим механизмом не предусмотрено.

### Уточнения от 27 декабря

- [Сроки](src/extras/schedule.rs) сверены с [TodoRecurrenceServiceTests](https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/TodoRecurrenceServiceTests.cs). Если ежедневную задачу без времени за вчера завершить сегодня, сохраняется сегодняшний повтор. Еженедельный или ежемесячный повтор пропускает день завершения целиком.
- [Преобразование Markdown](src/extras/notes/conversion.rs) сверено с [TodoQuickCaptureUxUpgradeTests](https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/TodoQuickCaptureUxUpgradeTests.cs). Проверены отдельные задачи, шаги с флажками, сохранение пояснений и ограничения размера. Для одного преобразования предел составляет 1 000 пунктов и 512 КиБ текста. Вложения остаются ссылками внутри профиля.
- В [карточке дня](src/glance/faces.rs) цвет берётся из [метки задачи](src/extras/tasks.rs). Ориентиром служит [GlanceWidgetContent.Faces](https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Controls/WidgetContents/GlanceWidgetContent.Faces.cs). В проверке компактной недели нажатие по дате и уход указателя оставляют в карточке незавершённую задачу с её цветом.

## Как оценивать результат

1. **Соответствие оригиналу.** Сравнивайте конкретный сценарий, его результат и состояние после повторного открытия. В таблице перечислены известные границы переноса. Число типов окон или шаблонов не даёт процента готовности.
2. **Воспроизводимость.** Версия проекта и зависимости заданы в [Cargo.toml](Cargo.toml) и [Cargo.lock](Cargo.lock). Для повторения сверки шаблонов нужна копия каталога [Templates][templates] указанной ревизии по пути `../src/DeskBox/Assets/CustomWidgets/Templates` относительно `glide`. Оба теста пропускаются при обычном запуске. Команды ниже выбирают каждый тест по точному имени.
3. **Безопасность и автономность.** Используйте отдельный тестовый профиль и вымышленные данные. Локальная сверка шаблонов обходится без сетевых служб и учётных данных. Доступ к внешним провайдерам, файлам, буферу и изменениям данных проверяйте отдельно с возможностью отказа.
4. **Сборка и русский интерфейс.** [Сценарий выпуска](release.ps1) собирает EXE для Windows x64 и передаёт его [проверке окон](check.ps1) с отдельным профилем. Автоматические кадры помогают выявить ошибки запуска. Читаемость русского текста, разные масштабы и работа на чистой системе без .NET требуют отдельной проверки.

Для повторения двух проверок откройте отдельный сеанс PowerShell в `glide`. Понадобятся Windows, локально подготовленные зависимости и эталонные шаблоны.

```powershell
$env:GLIDE_RUST_TEST_PROFILE = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), [System.Guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($env:GLIDE_RUST_TEST_PROFILE)
cargo test --offline --locked -j 1 studio::tests::reference::reference_manifests_and_rendering -- --exact --ignored --test-threads=1
cargo test --offline --locked -j 1 studio::script::upstream::local_widget_templates -- --exact --ignored --test-threads=1
```

[upstream]: https://github.com/Tianyu199509/DeskBox/tree/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194
[services]: https://github.com/Tianyu199509/DeskBox/tree/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services
[tests]: https://github.com/Tianyu199509/DeskBox/tree/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests
[registry]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/WidgetRegistry.cs#L61-L71
[kinds]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/WidgetKindCoverageTests.cs
[templates]: https://github.com/Tianyu199509/DeskBox/tree/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Assets/CustomWidgets/Templates
[show]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Features/Interaction/WidgetLayerService.ShowDesktop.cs
[FileStackPopoverAndGroupDropRoutingTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/FileStackPopoverAndGroupDropRoutingTests.cs
[TodoNaturalScheduleTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/TodoNaturalScheduleTests.cs
[QuickCaptureServiceTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/QuickCaptureServiceTests.cs
[GlanceCalendarDayChangeAndDecorationTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/GlanceCalendarDayChangeAndDecorationTests.cs
[WeatherReliabilityTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/WeatherReliabilityTests.cs
[MusicTimelineExtrapolationTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/MusicTimelineExtrapolationTests.cs
[ClipboardPrivacyAndConcurrencyTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/ClipboardPrivacyAndConcurrencyTests.cs
[SearchWidgetViewModelTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/SearchWidgetViewModelTests.cs
[CustomWidgetScriptEngineTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/CustomWidgetScriptEngineTests.cs
[WidgetLayoutStoreTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/WidgetLayoutStoreTests.cs
[CustomWidgetStudioAiAndMcpTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/CustomWidgetStudioAiAndMcpTests.cs
[PersonalMcpTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/PersonalMcpTests.cs
[CloudBackupDomains]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/CloudBackupDomains.cs
[DeskBoxDataBackupService]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/DeskBoxDataBackupService.cs
[CloudBackupScopedTests]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/tests/DeskBox.Tests/CloudBackupScopedTests.cs
[SearchWidgetContentProvider]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/Search/SearchWidgetContentProvider.cs
[CustomWidgetRecycleBinService]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/CustomWidgetRuntime/CustomWidgetRecycleBinService.cs
[DisplayPlacementResolver]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/DisplayPlacementResolver.cs
[DesktopIconPositionService]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/DesktopOrganization/DesktopIconPositionService.cs
[TodoNotificationActivationRouter]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/TodoNotificationActivationRouter.cs
[PowerToysPeekPreviewService]: https://github.com/Tianyu199509/DeskBox/blob/b0adc5e4668f7beeb51de2b0c88ae8c3ec97c194/src/DeskBox/Services/PowerToysPeekPreviewService.cs
