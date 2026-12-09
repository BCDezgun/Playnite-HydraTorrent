# 🐉 HydraTorrent

**Download Manager Plugin for Playnite**

---

<div align="center">

[🇬🇧 English](#-english) • [🇷🇺 Русский](#-русский)

![Playnite Plugin](https://img.shields.io/badge/Playnite-Plugin-blue)
![License](https://img.shields.io/badge/License-MIT-green)
![Version](https://img.shields.io/badge/Version-2.0.0-orange)

</div>

---

<a id="-english"></a>
# 🇬🇧 English

## ⚠️ Disclaimer

> **This plugin is a technical tool for managing torrent downloads within Playnite.**
> 
> It does not host, distribute, or provide any copyrighted content. Users are responsible for:
> - Ensuring they have legal rights to download any content
> - Complying with their local copyright laws
> - Using this plugin only with legally obtained torrents
> 
> The developer is not responsible for any misuse of this plugin.

---

## 📖 Description

**HydraTorrent** is a library plugin for [Playnite](https://playnite.link/) that integrates torrent download management directly into your game library. It has its own built-in download engine (BitTorrent + multi-connection direct downloads, no external client needed) and provides a seamless download experience with intelligent automation, queue management, and real-time status tracking.

---

## ✨ Key Features

### 🤖 Smart Automation
- **Auto Game Setup** — Detects game type (Repack/Portable) and configures Play/Install actions automatically
- **IGDB Autocomplete** — Real-time game name suggestions as you type
- **Steam Metadata** — Auto-downloads game info, artwork, and covers (25+ languages)
- **SteamGridDB Integration** — High-quality covers, backgrounds, and icons

### 📥 Download Management
- **Built-in Torrent Engine** — MonoTorrent-based client with DHT, PEX, local peer discovery, UPnP/NAT-PMP and fast resume; no qBittorrent required
- **Direct Downloads** — Multi-connection, resumable HTTP downloads with support for PixelDrain, Gofile, MediaFire, Rootz, FileKeeper and FuckingFast links
- **Download Source Picker** — Choose torrent or a specific file hoster per release, or set a preferred method
- **Auto-Extraction** — Archives (.zip natively, .rar/.7z/multi-part via 7-Zip) are unpacked after download
- **Queue System** — Add multiple games with priority control
- **Force Start** — Prioritize any queued download instantly
- **Auto-Continue** — Next game starts automatically when current completes
- **Pause/Resume** — Full control with instant UI feedback
- **Speed Graphs** — Real-time download/upload visualization

### 🔎 Search
- **Regex Search** — Toggle `.*` or type `/pattern/flags` (e.g. `/^elden.*v1\.1\d/`; add `c` for case-sensitive)
- **Latest Version Sorting** — Results are ordered by parsed version (`v1.2.3`, `Build 1234`, `Update 7`…), newest first
- **Latest Version Only** — Filter to show just the newest release of each game

### 📊 Tracking & Stats
- **Statistics Dashboard** — Track downloads, size, time, speed, ratio, and top games
- **Completed Tab** — History with completion date, size, ratio, and duration
- **Discord Rich Presence** — Show what you're downloading with game artwork
- **Seeding Settings** — Configure ratio thresholds and auto-removal

### 🎨 Visual Polish
- **Game Preview Banner** — See game info before searching torrents
- **2:3 Aspect Ratio Covers** — Native vertical covers (no cropping!)
- **Animated UI** — Search button effects, fade-in transitions
- **Background Images** — Immersive game artwork with gradient mask

---

## 📸 Screenshots

### Search & Add to Library
![Search Demo](screenshots/search+add.gif)
*IGDB autocomplete, game preview, Steam metadata auto-download*

### Download & Discord Integration
![Download Demo](screenshots/download+discord.gif)
*Progress overlay, speed graphs, Discord Rich Presence*

---

## 📋 Requirements

| Requirement | Version |
|-------------|---------|
| Playnite | 10.x or higher |
| .NET Framework | 4.7.2 or higher |
| 7-Zip (optional) | For extracting .rar / .7z archives |
| Operating System | Windows 10/11 |

---

## 🚀 Installation

1. Download the latest release from [Releases](https://github.com/BCDezgun/Playnite-HydraTorrent/releases)
2. Double-click the `.pext` file to install
3. Restart Playnite
4. (Optional) Adjust download engine settings in plugin settings

---

## ⚙️ Configuration

### Download Engine
The engine starts with Playnite; no setup is required. In **Download Engine** settings you can change:
- Listen port (forward it on your router if UPnP is disabled), speed limits and connection count
- DHT, UPnP/NAT-PMP, local peer discovery and extra public trackers
- Connections per direct download and the preferred download method (ask / torrent / direct)
- Automatic archive extraction and whether to delete archives afterwards

> Downloads queued with the old qBittorrent version are re-added to the built-in engine the first time they are resumed. Existing files are re-checked, not downloaded again.

### Plugin Settings
1. Open Playnite
2. Go to **Settings** → **Plugins** → **HydraTorrent**
3. (Optional) Review **Download Engine** settings
4. (Optional) Add SteamGridDB API key for artwork
5. (Optional) Configure seeding settings
6. Save settings

---

## 🎮 Usage

### Adding Games
1. Open **Hydra Hub** from sidebar (🐉 icon)
2. Type game name (autocomplete suggestions appear)
3. Click search or select from suggestions
4. Double-click result to add to library
5. Click **Install** to start download

### Managing Queue
- **⬆️⬇️** — Move game up/down in queue
- **▶️** — Force start this game
- **⏸️** — Pause/Resume download
- **❌** — Remove from queue

### After Download
- **Repack** — Install action created automatically
- **Portable** — Play action created, game ready to launch
- **Statistics** — View in Statistics tab
- **Completed** — Check Completed tab for history

---

## 📌 Theme Integration (Optional)

**For FusionX theme users:** To enable download progress overlay in game details, add the integration file to:
%AppData%\Playnite\Themes\Desktop\FusionX\Views\

Download: [DetailsViewGameOverview.xaml](https://github.com/BCDezgun/Playnite-HydraTorrent/releases)

---

## 🐛 Troubleshooting

| Problem | Solution |
|---------|----------|
| Torrent stuck on metadata / no peers | Check firewall allows Playnite; forward the listen port or enable UPnP |
| Direct download fails with "web page instead of a file" | Host needs a captcha/login or the link expired; try another source |
| Archives not extracted | Install 7-Zip (needed for .rar / .7z) |
| Downloads don't start | Verify download path exists and has write permissions |
| No autocomplete suggestions | Check internet connection (IGDB API required) |
| No game covers | Add SteamGridDB API key in settings |
| UI doesn't update | Restart Playnite or reload plugin |

---

## 📄 License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

---

## 🤝 Contributing

Contributions are welcome! Please feel free to submit a Pull Request.

1. Fork the repository
2. Create your feature branch (`git checkout -b feature/AmazingFeature`)
3. Commit your changes (`git commit -m 'Add some AmazingFeature'`)
4. Push to the branch (`git push origin feature/AmazingFeature`)
5. Open a Pull Request

---

## 📬 Contact

- **Issues:** [GitHub Issues](https://github.com/BCDezgun/Playnite-HydraTorrent/issues)
- **Discussions:** [GitHub Discussions](https://github.com/BCDezgun/Playnite-HydraTorrent/discussions)

---

<a id="-русский"></a>
# 🇷🇺 Русский

## ⚠️ Отказ от ответственности

> **Этот плагин является техническим инструментом для управления загрузками через торренты в Playnite.**
> 
> Он не хранит, не распространяет и не предоставляет защищённый авторским правом контент. Пользователи несут ответственность за:
> - Соблюдение авторских прав при загрузке контента
> - Соответствие локальному законодательству
> - Использование только с легально полученными торрентами
> 
> Разработчик не несёт ответственности за неправильное использование плагина.

---

## 📖 Описание

**HydraTorrent** — это библиотечный плагин для [Playnite](https://playnite.link/), который интегрирует управление торрент-загрузками прямо в вашу игровую библиотеку. Плагин имеет собственный встроенный движок загрузки (BitTorrent + многопоточные прямые загрузки, внешний клиент не нужен) и предоставляет удобный интерфейс с интеллектуальной автоматизацией, управлением очередью и отслеживанием статуса в реальном времени.

---

## ✨ Основные возможности

### 🤖 Умная автоматизация
- **Автонастройка игр** — Определяет тип игры (Repack/Portable) и создаёт действия автоматически
- **Автодополнение IGDB** — Подсказки названий игр в реальном времени
- **Метаданные Steam** — Автозагрузка информации, обложек и артов (25+ языков)
- **Интеграция SteamGridDB** — Высококачественные обложки, фоны и иконки

### 📥 Управление загрузками
- **Встроенный торрент-движок** — Клиент на базе MonoTorrent с DHT, PEX, поиском локальных пиров, UPnP/NAT-PMP и быстрым возобновлением; qBittorrent не нужен
- **Прямые загрузки** — Многопоточные HTTP-загрузки с докачкой; поддержка PixelDrain, Gofile, MediaFire, Rootz, FileKeeper и FuckingFast
- **Выбор источника** — Торрент или конкретный файлообменник для каждого релиза, либо предпочтительный способ в настройках
- **Автораспаковка** — Архивы (.zip встроенно, .rar/.7z/многотомные через 7-Zip) распаковываются после загрузки
- **Система очереди** — Добавление нескольких игр с управлением приоритетами
- **Принудительный запуск** — Мгновенный запуск любой игры из очереди
- **Авто-продолжение** — Следующая игра запускается автоматически
- **Пауза/Возобновление** — Полный контроль с мгновенной обратной связью
- **Графики скорости** — Визуализация загрузки/отдачи в реальном времени

### 🔎 Поиск
- **Поиск по регулярным выражениям** — Кнопка `.*` или ввод `/шаблон/флаги` (например `/^elden.*v1\.1\d/`; флаг `c` — с учётом регистра)
- **Сортировка по версии** — Результаты упорядочены по распознанной версии (`v1.2.3`, `Build 1234`, `Update 7`…), новые сверху
- **Только последняя версия** — Фильтр, оставляющий только самый новый релиз каждой игры

### 📊 Отслеживание и статистика
- **Панель статистики** — Отслеживание загрузок, размера, времени, скорости, рейтинга
- **Вкладка завершённых** — История с датой, размером, рейтингом и длительностью
- **Discord Rich Presence** — Показывайте что скачиваете с обложкой игры
- **Настройки сидирования** — Настройка порогов рейтинга и автоудаления

### 🎨 Визуальная полировка
- **Баннер превью игры** — Информация об игре перед поиском торрентов
- **Обложки 2:3** — Нативные вертикальные обложки (без обрезки!)
- **Анимированный UI** — Эффекты кнопки поиска, плавные переходы
- **Фоновые изображения** — Иммерсивные арты игр с градиентной маской

---

## 📸 Скриншоты

### Поиск и добавление в библиотеку
![Демо поиска](screenshots/search+add.gif)
*Автодополнение IGDB, превью игры, автозагрузка метаданных Steam*

### Загрузка и интеграция с Discord
![Демо загрузки](screenshots/download+discord.gif)
*Оверлей прогресса, графики скорости, Discord Rich Presence*

---

## 📋 Требования

| Требование | Версия |
|------------|--------|
| Playnite | 10.x или выше |
| .NET Framework | 4.7.2 или выше |
| 7-Zip (опционально) | Для распаковки .rar / .7z |
| Операционная система | Windows 10/11 |

---

## 🚀 Установка

1. Скачайте последнюю версию из [Releases](https://github.com/BCDezgun/Playnite-HydraTorrent/releases)
2. Дважды кликните на файл `.pext` для установки
3. Перезапустите Playnite
4. (Опционально) Настройте движок загрузки в настройках плагина

---

## ⚙️ Настройка

### Движок загрузки
Движок запускается вместе с Playnite, настройка не требуется. В разделе **Движок загрузки** можно изменить:
- Порт (пробросьте его на роутере, если UPnP выключен), ограничения скорости и число соединений
- DHT, UPnP/NAT-PMP, поиск локальных пиров и дополнительные публичные трекеры
- Число потоков прямой загрузки и предпочтительный способ (спрашивать / торрент / прямая)
- Автоматическую распаковку архивов и удаление архивов после неё

> Загрузки, добавленные в очередь старой версией с qBittorrent, переносятся во встроенный движок при первом возобновлении. Существующие файлы перепроверяются, а не скачиваются заново.

### Настройки плагина
1. Откройте Playnite
2. Перейдите в **Настройки** → **Плагины** → **HydraTorrent**
3. (Опционально) Проверьте настройки **Движок загрузки**
4. (Опционально) Добавьте API ключ SteamGridDB для артов
5. (Опционально) Настройте параметры сидирования
6. Сохраните настройки

---

## 🎮 Использование

### Добавление игр
1. Откройте **Hydra Hub** из боковой панели (иконка 🐉)
2. Введите название игры (появятся подсказки автодополнения)
3. Нажмите поиск или выберите из подсказок
4. Дважды кликните на результат для добавления в библиотеку
5. Нажмите **Установить** для начала загрузки

### Управление очередью
- **⬆️⬇️** — Переместить игру вверх/вниз в очереди
- **▶️** — Принудительно запустить эту игру
- **⏸️** — Пауза/Возобновление загрузки
- **❌** — Удалить из очереди

### После загрузки
- **Repack** — Действие установки создано автоматически
- **Portable** — Действие запуска создано, игра готова к запуску
- **Статистика** — Просмотр во вкладке Статистика
- **Завершённые** — Проверьте вкладку Завершённые для истории

---

## 📌 Интеграция с темой (Опционально)

**Для пользователей темы FusionX:** Чтобы включить оверлей прогресса загрузки в деталях игры, добавьте файл интеграции в:
%AppData%\Playnite\Themes\Desktop\FusionX\Views\
Скачать: [DetailsViewGameOverview.xaml](https://github.com/BCDezgun/Playnite-HydraTorrent/releases)

---

## 🐛 Решение проблем

| Проблема | Решение |
|----------|---------|
| Торрент завис на метаданных / нет пиров | Разрешите Playnite в брандмауэре; пробросьте порт или включите UPnP |
| Прямая загрузка: «web page instead of a file» | Хостинг требует капчу/вход или ссылка устарела; выберите другой источник |
| Архивы не распаковываются | Установите 7-Zip (нужен для .rar / .7z) |
| Загрузки не начинаются | Убедитесь что путь загрузки существует и есть права на запись |
| Нет подсказок автодополнения | Проверьте интернет-соединение (требуется IGDB API) |
| Нет обложек игр | Добавьте API ключ SteamGridDB в настройках |
| UI не обновляется | Перезапустите Playnite или перезагрузите плагин |

---

## 📄 Лицензия

Этот проект лицензирован под лицензией MIT — подробности в файле [LICENSE](LICENSE).

---

## 🤝 Участие в разработке

Вклад приветствуется! Не стесняйтесь отправить Pull Request.

1. Форкните репозиторий
2. Создайте ветку для функции (`git checkout -b feature/AmazingFeature`)
3. Закоммитьте изменения (`git commit -m 'Add some AmazingFeature'`)
4. Отправьте в ветку (`git push origin feature/AmazingFeature`)
5. Откройте Pull Request

---

## 📬 Контакты

- **Баги:** [GitHub Issues](https://github.com/BCDezgun/Playnite-HydraTorrent/issues)
- **Обсуждения:** [GitHub Discussions](https://github.com/BCDezgun/Playnite-HydraTorrent/discussions)

---

<div align="center">

**Made with ❤️ for Playnite Community**

⭐ Star this repo if you find it useful!

</div>