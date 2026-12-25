<div align="center">

<img src="Assets/opticore_icon.png" alt="OptiCore Logo" width="96" height="96" />

# OptiCore

**Нативный оптимизатор Windows 10 / 11 для слабых и игровых ПК**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-dc2626?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/pupsikozz03-dot/OptiCore/releases)
[![Framework](https://img.shields.io/badge/.NET-8.0%20WPF-161214?style=for-the-badge&logo=dotnet&logoColor=ef4444)](https://dotnet.microsoft.com/)
[![Single File](https://img.shields.io/badge/Build-Single%20EXE%20(~1%20MB)-dc2626?style=for-the-badge)](https://github.com/pupsikozz03-dot/OptiCore/releases/latest)

[Скачать OptiCore.exe](https://github.com/pupsikozz03-dot/OptiCore/releases/latest) • [Возможности](#-возможности) • [Пресеты и твики](#-пресеты-и-твики) • [Сборка из исходников](#-сборка-из-исходников)

</div>

---

## О проекте

**OptiCore** — лёгкое нативное Windows-приложение на **C# / .NET 8 WPF** (один `.exe` файл ~1 МБ без Electron, браузеров и фоновых служб). Создано для быстрой и безопасной настройки слабых, офисных и игровых компьютеров: от отключения лишней фоновой нагрузки до снижения сетевых и графических задержек.

* **Без лишнего веса:** один исполняемый файл `OptiCore.exe`.
* **Прозрачность и откат:** большинство твиков можно откатить в один клик, перед применением автоматически создаётся бэкап веток реестра.
* **Умное уведомление о перезагрузке:** если применённые параметры требуют перезагрузки Windows, появляется баннер с кнопками **«Перезагрузить сейчас»** и **«Перезагрузить позже»**.

---

## Возможности

| Модуль | Что делает |
| :--- | :--- |
| **Живая телеметрия** | Мониторинг CPU, RAM (`GlobalMemoryStatusEx`), всех подключённых локальных дисков, активной схемы питания и версии Windows 10/11 в реальном времени. |
| **Быстрые пресеты** | 4 готовых профиля оптимизации в 1 клик или загрузка профиля в список для ручной проверки. |
| **24 твика (6 категорий)** | Поиск, фильтрация по категориям, пометка *«Активно»*, *«Безопасно»*, *«Нужен Админ»*, *«Нужна перезагрузка»*, откат обратимых настроек. |
| **Очистка и RAM Trim** | Сканер и очистка `%TEMP%`, `Windows\Temp`, кэша `SoftwareDistribution`, эскизов `thumbcache`, отчётов `WER`, Корзины + мгновенный сброс рабочего набора ОЗУ (`EmptyWorkingSet`). |
| **Менеджер автозагрузки** | Просмотр и включение/отключение программ в `HKCU` и `HKLM` через `StartupApproved`. |
| **Бэкап и журнал** | Экспорт веток реестра (`reg export`), создание точки восстановления Windows (`Checkpoint-Computer`) и история всех операций. |
| **Быстрые инструменты** | Перезапуск `explorer.exe` (чтобы UI-твики применились без перезагрузки ПК), сброс DNS-кэша и копирование конфигурации ПК. |

---

## Пресеты и твики

### Готовые пресеты
1. **Слабый ПК: Максимум FPS** — разгрузка CPU, RAM и диска для старых или бюджетных систем.
2. **Игровой буст (Low Latency)** — приоритет GPU/CPU, отключение GameDVR, акселерации мыши и сетевого троттлинга.
3. **Безопасный режим (без админа)** — только пользовательские настройки без изменения системных служб.
4. **Тихий баланс** — ускорение интерфейса и отключение телеметрии с сохранением поиска и визуальных эффектов.

<details>
<summary><b>Полный список из 24 твиков по категориям</b></summary>

* **Система и Питание:**
  * Максимальная производительность питания (Ultimate / High Performance + fallback на `PROCTHROTTLEMIN/MAX = 100` для ноутбуков)
  * Отключение гибернации (`powercfg -h off`)
  * Отключение службы `SysMain` (Superfetch)
  * Отключение индексации `WSearch`
  * Ускорение отклика меню (`MenuShowDelay = 20`) и завершения зависших задач
  * Запрет фоновых UWP-приложений
  * Ускорение выключения и перезагрузки (`WaitToKillServiceTimeout = 2000`)
* **Графика и UI:**
  * Визуальные эффекты на быстродействие (с сохранением сглаживания шрифтов)
  * Отключение прозрачности (Acrylic / Mica)
  * Отключение виджетов и «Новости и интересы» (Win 10/11)
  * Отключение советов и рекламы Windows
* **Игры и FPS:**
  * Включение Game Mode
  * Включение Hardware-Accelerated GPU Scheduling (HAGS)
  * Отключение Xbox Game DVR и фоновой записи
  * Повышение приоритета игр в планировщике (MMCSS)
  * Отключение акселерации мыши (1:1 Raw)
  * Отключение залипания клавиш (Sticky Keys)
* **Сеть и Пинг:**
  * Отключение `NetworkThrottlingIndex`
  * Отключение алгоритма Нейгла (`TcpAckFrequency` / `TCPNoDelay`)
  * Очистка DNS-кэша (`ipconfig /flushdns`)
* **Приватность:**
  * Отключение телеметрии (`AllowTelemetry = 0`, `DiagTrack`, `dmwappushservice`)
  * Отключение рекламного ID и веб-поиска в Пуске
  * Отключение службы отчётов об ошибках (`WerSvc`)
* **Память:**
  * Мгновенный сброс ОЗУ (`EmptyWorkingSet`)

</details>

---

## Быстрый старт

1. Перейдите в [Releases](https://github.com/pupsikozz03-dot/OptiCore/releases/latest) и скачайте **`OptiCore.exe`**.
2. Запустите файл (требуется **.NET 8 Desktop Runtime**).
3. Для системных твиков нажмите **«Перезапустить как Админ»** в левом меню приложения.

---

## Сборка из исходников

Требуется [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) на Windows:

```powershell
git clone https://github.com/pupsikozz03-dot/OptiCore.git
cd OptiCore
dotnet publish OptiCore.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ./publish
```

Готовый файл появится в `./publish/OptiCore.exe`.

---

## Структура проекта

```text
OptiCore/
├── Assets/               # Иконка приложения (PNG и multi-size ICO)
├── Fonts/                # Встроенный шрифт Rubik
├── Services/
│   ├── TelemetryService.cs   # CPU, RAM, динамические диски, ОС, питание
│   └── OptimizerService.cs   # Твики, пресеты, очистка, RAM Trim, автозагрузка, бэкапы
├── MainWindow.xaml       # Основной интерфейс
├── MainWindow.xaml.cs    # Логика вкладок, анимаций и обработчиков
├── Theme.xaml            # Тёмно-красная дизайн-система и кастомные контролы
└── OptiCore.csproj       # Конфигурация .NET 8 WPF
```
