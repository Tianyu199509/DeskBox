//! Original local, script-free examples. Fields use the public v1 manifest format.
pub(super) const ALL: &[(&str, &str, &str)] = &[
    (
        "Счётчик",
        "\u{e8ef}",
        r#"{
      "schemaVersion":1,"id":"glide.counter","name":"Счётчик",
      "state":{"count":0,"goal":10},"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["summary","controls","goal"]},
        "summary":{"type":"Card","tone":"accent","children":["caption","total","bar","done"]},
        "caption":{"type":"Text","style":"caption","text":"Прогресс"},
        "total":{"type":"Text","style":"hero","text":"${state.count} из ${state.goal}"},
        "bar":{"type":"ProgressBar","value":"${state.count}","max":"${state.goal}"},
        "done":{"type":"Text","text":"Цель достигнута","color":"success","when":"${state.count >= state.goal}"},
        "controls":{"type":"Stack","orientation":"horizontal","children":["add","minus","reset"]},
        "add":{"type":"Button","text":"+1","variant":"accent","onClick":{"type":"state.increment","key":"count","value":1}},
        "minus":{"type":"Button","text":"−1","onClick":{"type":"state.increment","key":"count","value":-1,"guard":"${state.count > 0}"}},
        "reset":{"type":"Button","text":"Сбросить","onClick":{"type":"state.set","key":"count","value":0}},
        "goal":{"type":"NumberBox","bind":"state.goal","title":"Цель","min":1,"max":100000}
      }
    }"#,
    ),
    (
        "Журнал",
        "\u{e70f}",
        r#"{
      "schemaVersion":1,"id":"glide.journal","name":"Журнал",
      "state":{"input":""},"sources":[{"type":"clock","intervalMs":1000}],
      "collections":{"journal":{"maxItems":200}},"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["input","save","entries"]},
        "input":{"type":"TextArea","bind":"state.input","placeholder":"Записать мысль или событие"},
        "save":{"type":"Button","text":"Сохранить","variant":"accent","enabled":"${state.input != ''}","onClick":[
          {"type":"collection.prepend","collection":"journal","item":{"content":"${state.input}","time":"${$clock.date}   ${$clock.time}"}},
          {"type":"state.set","key":"input","value":""}
        ]},
        "entries":{"type":"List","collection":"journal","itemTemplate":"entry","emptyText":"Здесь появятся записи"},
        "entry":{"type":"Card","children":["time","message"]},
        "time":{"type":"Text","style":"caption","text":"${$item.time}"},
        "message":{"type":"Text","text":"${$item.content}"}
      }
    }"#,
    ),
    (
        "Часы",
        "\u{e823}",
        r#"{
      "schemaVersion":1,"id":"glide.clock","name":"Часы",
      "state":{"utc":true},"sources":[{"type":"clock","intervalMs":1000}],"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["local","world","toggle"]},
        "local":{"type":"Card","tone":"accent","children":["date","now"]},
        "date":{"type":"Text","style":"caption","text":"Сегодня   ${$clock.date}"},
        "now":{"type":"Text","style":"hero","text":"${$clock.fullTime}"},
        "world":{"type":"KeyValueRow","title":"Время UTC","value":"${$clock.utcTime}","when":"${state.utc}"},
        "toggle":{"type":"Toggle","bind":"state.utc","text":"Показывать UTC"}
      }
    }"#,
    ),
    (
        "Бюджет",
        "\u{e8ab}",
        r#"{
      "schemaVersion":1,"id":"glide.budget","name":"Бюджет",
      "state":{"amount":100,"label":""},"collections":{"records":{"maxItems":200}},"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["name","line","ledger"]},
        "name":{"type":"Input","bind":"state.label","placeholder":"Статья расходов"},
        "line":{"type":"Wrap","children":["amount","save"]},
        "amount":{"type":"NumberBox","title":"Сумма, ₽","bind":"state.amount","min":0,"max":100000000},
        "save":{"type":"Button","text":"Добавить","variant":"accent","enabled":"${state.label != ''}","onClick":[
          {"type":"collection.prepend","collection":"records","item":{"title":"${state.label}","cost":"${state.amount}"}},
          {"type":"state.set","key":"label","value":""}
        ]},
        "ledger":{"type":"Table","collection":"records","searchable":true,"columns":[
          {"key":"title","header":"Расходы","editable":true,"type":"text"},
          {"key":"cost","header":"Сумма, ₽","editable":true,"type":"number","aggregate":"sum"}
        ]}
      }
    }"#,
    ),
    (
        "Список дел",
        "\u{e73a}",
        r#"{
      "schemaVersion":1,"id":"glide.checklist","name":"Список дел",
      "state":{"task":"","hide":false},"collections":{"tasks":{"maxItems":150}},"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["input","bar","list"]},
        "input":{"type":"Input","bind":"task","placeholder":"Новая задача"},
        "bar":{"type":"Wrap","children":["add","filter"]},
        "add":{"type":"Button","text":"Добавить","variant":"accent","enabled":"${state.task != ''}","onClick":[
          {"type":"collection.append","collection":"tasks","item":{"text":"${state.task}","done":false}},
          {"type":"state.set","key":"task","value":""}
        ]},
        "filter":{"type":"Toggle","text":"Только активные","bind":"hide"},
        "list":{"type":"List","items":"${tasks}","itemTemplate":"row","emptyText":"Список пока пуст"},
        "row":{"type":"CheckBox","value":"${$item.done}","when":"${!state.hide || !$item.done}","text":"${$item.text}",
          "onChange":{"type":"collection.update","collection":"tasks","targetId":"${$item.id}","item":{"done":"${$value}"}}}
      }
    }"#,
    ),
    (
        "Обработка текста",
        "\u{e8d2}",
        r#"{
      "schemaVersion":1,"id":"glide.text","name":"Обработка текста",
      "state":{"source":"","result":""},"root":"body",
      "elements":{
        "body":{"type":"Stack","children":["editor","tools","out"]},
        "editor":{"type":"TextArea","placeholder":"Введите текст или JSON","bind":"state.source"},
        "tools":{"type":"Wrap","children":["upper","lower","count","pretty","minify"]},
        "upper":{"type":"Button","text":"АБВ","onClick":{"type":"text.transform","key":"result","format":"upper","text":"${state.source}"}},
        "lower":{"type":"Button","text":"абв","onClick":{"type":"text.transform","key":"result","format":"lower","text":"${state.source}"}},
        "count":{"type":"Button","text":"Число слов","onClick":{"type":"text.transform","key":"result","format":"wordCount","text":"${state.source}"}},
        "pretty":{"type":"Button","text":"JSON","onClick":{"type":"text.transform","key":"result","format":"jsonPretty","text":"${state.source}"}},
        "minify":{"type":"Button","text":"Сжать","onClick":{"type":"text.transform","key":"result","format":"jsonMinify","text":"${state.source}"}},
        "out":{"type":"TextArea","bind":"state.result","placeholder":"Результат"}
      }
    }"#,
    ),
    (
        "Проекты",
        "\u{e8f1}",
        r#"{
      "schemaVersion":1,"id":"glide.projects","name":"Проекты","root":"body",
      "description":"Записывайте этапы, сроки и готовность. В таблице можно менять значения и сортировать строки.",
      "state":{"name":"","deadline":""},"collections":{"projects":{"maxItems":300}},
      "elements":{
        "body":{"type":"Stack","children":["task","due","save","board"]},
        "task":{"type":"Input","placeholder":"Название работы","bind":"state.name"},
        "due":{"type":"Input","placeholder":"Срок, например 2027-02-10","bind":"state.deadline"},
        "save":{"type":"Button","text":"Добавить этап","variant":"accent","enabled":"${state.name != ''}","onClick":[
          {"type":"collection.prepend","collection":"projects","item":{"work":"${state.name}","due":"${state.deadline}","progress":0}},
          {"type":"state.set","key":"name","value":""},{"type":"state.set","key":"deadline","value":""}
        ]},
        "board":{"type":"Table","searchable":true,"collection":"projects","columns":[
          {"key":"work","header":"Этап","type":"text","editable":true,"aggregate":"count"},
          {"key":"due","header":"Срок","type":"text","editable":true},
          {"key":"progress","header":"Готово, %","type":"number","editable":true,"aggregate":"avg"}
        ]}
      }
    }"#,
    ),
    (
        "Расписание",
        "\u{e787}",
        r#"{
      "schemaVersion":1,"id":"glide.agenda","name":"Расписание","root":"body",
      "description":"Добавьте встречи или занятия и выберите день недели.",
      "state":{"day":"Пн","time":"","event":"","all":false},"collections":{"events":{"maxItems":100}},
      "elements":{
        "body":{"type":"Stack","children":["days","event","time","controls","agenda"]},
        "days":{"type":"Segmented","bind":"state.day","options":["Пн","Вт","Ср","Чт","Пт","Сб","Вс"]},
        "event":{"type":"Input","bind":"state.event","placeholder":"Встреча, занятие или дело"},
        "time":{"type":"Input","bind":"state.time","placeholder":"Время, например 14:30"},
        "controls":{"type":"Wrap","children":["add","all"]},
        "add":{"type":"Button","text":"Записать","variant":"accent","enabled":"${state.event != '' && state.time != ''}","onClick":[
          {"type":"collection.append","collection":"events","item":{"day":"${state.day}","time":"${state.time}","event":"${state.event}"}},
          {"type":"state.set","key":"event","value":""},{"type":"state.set","key":"time","value":""}
        ]},
        "all":{"type":"Toggle","text":"Вся неделя","bind":"state.all"},
        "agenda":{"type":"List","collection":"events","itemTemplate":"entry","emptyText":"Добавьте первое событие"},
        "entry":{"type":"Card","when":"${state.all || state.day == $item.day}","children":["stamp","title","edit"]},
        "stamp":{"type":"Badge","tone":"accent","text":"${$item.day}   ${$item.time}"},
        "title":{"type":"Text","style":"bodyStrong","text":"${$item.event}"},
        "edit":{"type":"Button","text":"На выбранный день","when":"${state.day != $item.day}",
          "onClick":{"type":"collection.update","collection":"events","targetId":"${$item.id}","item":{"day":"${state.day}"}}}
      }
    }"#,
    ),
    (
        "Таймер",
        "\u{e916}",
        r#"{
      "schemaVersion":1,"id":"glide.timer","name":"Таймер","root":"body",
      "description":"Обратный отсчёт с паузой. Завершение видно на экране, звука нет.",
      "state":{"minutes":25,"ends":0,"left":0,"running":false},
      "sources":[{"type":"clock","intervalMs":1000}],
      "computed":{"remaining":"${state.running ? state.ends - $clock.unixSeconds : state.left}"},
      "elements":{
        "body":{"type":"Stack","children":["display","actions","duration"]},
        "display":{"type":"Card","tone":"accent","children":["title","counter","finished","bar"]},
        "title":{"type":"Text","style":"caption","text":"${state.running ? 'Осталось' : 'Таймер'}"},
        "counter":{"type":"Text","style":"hero","text":"${$computed.remaining > 0 ? $computed.remaining : 0} сек."},
        "finished":{"type":"Badge","tone":"success","text":"Время вышло","when":"${state.running && $computed.remaining <= 0}"},
        "bar":{"type":"ProgressBar","value":"${$computed.remaining}","max":"${state.minutes * 60}"},
        "actions":{"type":"Wrap","children":["start","pause","resume","reset"]},
        "start":{"type":"Button","text":"Старт","variant":"accent","when":"${$computed.remaining <= 0}","onClick":[
          {"type":"state.set","key":"ends","value":"${$clock.unixSeconds + state.minutes * 60}"},
          {"type":"state.set","key":"running","value":true}
        ]},
        "pause":{"type":"Button","text":"Пауза","when":"${state.running && $computed.remaining > 0}","onClick":[
          {"type":"state.set","key":"left","value":"${$computed.remaining}"},{"type":"state.set","key":"running","value":false}
        ]},
        "resume":{"type":"Button","text":"Продолжить","variant":"accent","when":"${!state.running && state.left > 0}","onClick":[
          {"type":"state.set","key":"ends","value":"${$clock.unixSeconds + state.left}"},{"type":"state.set","key":"running","value":true}
        ]},
        "reset":{"type":"Button","text":"Сбросить","onClick":[
          {"type":"state.set","key":"left","value":0},{"type":"state.set","key":"running","value":false}
        ]},
        "duration":{"type":"Slider","title":"Минуты","min":1,"max":120,"step":1,"bind":"state.minutes","when":"${$computed.remaining <= 0}"}
      }
    }"#,
    ),
    (
        "Привычки",
        "\u{e73e}",
        r#"{
      "schemaVersion":1,"id":"glide.habits","name":"Привычки","root":"body",
      "description":"Отметки обновляются каждый день. Счётчик рядом с привычкой хранит число отмеченных дней.",
      "state":{"habit":""},"collections":{"habits":{"maxItems":60}},"sources":[{"type":"clock","intervalMs":1000}],
      "elements":{
        "body":{"type":"Stack","children":["today","name","add","items"]},
        "today":{"type":"Text","style":"subtitle","text":"Сегодня   ${$clock.date}"},
        "name":{"type":"Input","bind":"state.habit","placeholder":"Что хотите делать каждый день?"},
        "add":{"type":"Button","text":"Добавить привычку","variant":"accent","enabled":"${state.habit != ''}","onClick":[
          {"type":"collection.append","collection":"habits","item":{"name":"${state.habit}","last":"","days":0}},
          {"type":"state.set","key":"habit","value":""}
        ]},
        "items":{"type":"List","collection":"habits","itemTemplate":"habit"},
        "habit":{"type":"CheckBox","text":"${$item.name}   ·   дней отмечено — ${$item.days}",
          "value":"${$item.last == $clock.date}",
          "onChange":{"type":"collection.update","collection":"habits","targetId":"${$item.id}",
            "item":{"last":"${$value ? $clock.date : ''}","days":"${$value ? $item.days + 1 : $item.days - 1}"}}}
      }
    }"#,
    ),
    (
        "Цели",
        "\u{e7c1}",
        r#"{
      "schemaVersion":1,"id":"glide.targets","name":"Цели","root":"body",
      "description":"Задайте несколько целей и отмечайте прогресс по каждой отдельно.",
      "state":{"target":"","total":10},"collections":{"targets":{"maxItems":50}},
      "elements":{
        "body":{"type":"Stack","children":["goal","amount","add","entries"]},
        "goal":{"type":"Input","bind":"state.target","placeholder":"Например, прочесть книги"},
        "amount":{"type":"NumberBox","bind":"state.total","title":"Сколько нужно","min":1,"max":100000},
        "add":{"type":"Button","text":"Добавить цель","variant":"accent","enabled":"${state.target != ''}","onClick":[
          {"type":"collection.prepend","collection":"targets","item":{"title":"${state.target}","total":"${state.total}","done":0}},
          {"type":"state.set","key":"target","value":""}
        ]},
        "entries":{"type":"List","collection":"targets","itemTemplate":"goalcard"},
        "goalcard":{"type":"Card","children":["label","progress","step"]},
        "label":{"type":"Text","text":"${$item.title}   ·   ${$item.done} из ${$item.total}","style":"bodyStrong"},
        "progress":{"type":"ProgressBar","value":"${$item.done}","max":"${$item.total}"},
        "step":{"type":"Wrap","children":["more","less","complete"]},
        "more":{"type":"Button","text":"+1","enabled":"${$item.done < $item.total}",
          "onClick":{"type":"collection.update","collection":"targets","targetId":"${$item.id}","item":{"done":"${$item.done + 1}"}}},
        "less":{"type":"Button","text":"−1","enabled":"${$item.done > 0}",
          "onClick":{"type":"collection.update","collection":"targets","targetId":"${$item.id}","item":{"done":"${$item.done - 1}"}}},
        "complete":{"type":"Badge","tone":"success","text":"Готово","when":"${$item.done >= $item.total}"}
      }
    }"#,
    ),
    (
        "Закладки",
        "\u{e734}",
        r#"{
      "schemaVersion":1,"id":"glide.bookmarks","name":"Закладки","root":"body",
      "description":"Текстовый список адресов с поиском. Для перехода скопируйте адрес в свой браузер.",
      "state":{"title":"","address":""},"collections":{"links":{"maxItems":300}},
      "elements":{
        "body":{"type":"Stack","children":["title","address","add","catalog"]},
        "title":{"type":"Input","bind":"state.title","placeholder":"Название страницы"},
        "address":{"type":"Input","bind":"state.address","placeholder":"Адрес в виде текста"},
        "add":{"type":"Button","text":"Сохранить закладку","variant":"accent","enabled":"${state.address != ''}","onClick":[
          {"type":"collection.prepend","collection":"links","item":{"title":"${state.title || 'Без названия'}","address":"${state.address}"}},
          {"type":"state.set","key":"title","value":""},{"type":"state.set","key":"address","value":""}
        ]},
        "catalog":{"type":"Table","searchable":true,"collection":"links","columns":[
          {"key":"title","header":"Страница","type":"text","editable":true},
          {"key":"address","header":"Адрес","type":"text","editable":true}
        ]}
      }
    }"#,
    ),
    (
        "Вода",
        "\u{e9ca}",
        r#"{
      "schemaVersion":1,"id":"glide.water","name":"Вода","root":"body",
      "description":"Выберите объём стакана и отмечайте воду за текущий день.",
      "state":{"day":"","drank":0,"cup":250},"sources":[{"type":"clock","intervalMs":1000}],
      "computed":{"today":"${state.day == $clock.date ? state.drank : 0}"},
      "elements":{
        "body":{"type":"Stack","children":["summary","actions","cup"]},
        "summary":{"type":"Card","tone":"accent","children":["date","amount"]},
        "date":{"type":"Text","style":"caption","text":"Выпито за день   ·   ${$clock.date}"},
        "amount":{"type":"Text","style":"hero","text":"${$computed.today} мл"},
        "actions":{"type":"Wrap","children":["plus","minus"]},
        "plus":{"type":"Button","variant":"accent","text":"+${state.cup} мл","onClick":[
          {"type":"state.set","key":"drank","value":"${$computed.today + state.cup}"},{"type":"state.set","key":"day","value":"${$clock.date}"}
        ]},
        "minus":{"type":"Button","text":"−${state.cup} мл","enabled":"${$computed.today >= state.cup}",
          "onClick":{"type":"state.set","key":"drank","value":"${$computed.today - state.cup}"}},
        "cup":{"type":"NumberBox","title":"Объём стакана, мл","bind":"state.cup","min":1,"max":2000,"step":25}
      }
    }"#,
    ),
    (
        "Фрагменты",
        "\u{e8c8}",
        r#"{
      "schemaVersion":1,"id":"glide.snippets","name":"Фрагменты","root":"body",
      "description":"Храните заготовки текста. Кнопка в карточке возвращает содержимое в поле для правки.",
      "state":{"name":"","text":""},"collections":{"snippets":{"maxItems":100}},
      "elements":{
        "body":{"type":"Stack","children":["name","editor","save","snippets"]},
        "name":{"type":"Input","placeholder":"Заголовок фрагмента","bind":"state.name"},
        "editor":{"type":"TextArea","placeholder":"Текст для повторного использования","bind":"state.text"},
        "save":{"type":"Button","text":"Сохранить копию","variant":"accent","enabled":"${state.text != ''}","onClick":[
          {"type":"collection.prepend","collection":"snippets","item":{"title":"${state.name || 'Без названия'}","content":"${state.text}"}},
          {"type":"state.set","key":"text","value":""},{"type":"state.set","key":"name","value":""}
        ]},
        "snippets":{"type":"List","collection":"snippets","itemTemplate":"entry"},
        "entry":{"type":"Card","children":["title","code","reuse"]},
        "title":{"type":"Text","style":"bodyStrong","text":"${$item.title}"},
        "code":{"type":"CodeBlock","text":"${$item.content}"},
        "reuse":{"type":"Button","text":"В редактор","enabled":"${state.text == '' && state.name == ''}","onClick":[
          {"type":"state.set","key":"name","value":"${$item.title}"},{"type":"state.set","key":"text","value":"${$item.content}"}
        ]}
      }
    }"#,
    ),
];
