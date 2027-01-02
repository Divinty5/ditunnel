# Документация Di-Tunnel

[Общий стабильный релиз 0.7.7](release-0.7.7.md) объединяет Windows, Android и Linux. [Последний общий выпуск и пакеты](https://github.com/Divinty5/ditunnel/releases/latest). Последний предварительный выпуск — [0.7.7-audit.3](release-0.7.7-audit.3.md), [план 0.8.0](release-readiness-0.8.0.md).

**Содержание**

[Реестр проблем](#nav-реестр-проблем) · [Действующие инструкции](#nav-действующие-инструкции) · [Архитектура и системные проверки](#nav-архитектура-и-системные-проверки) · [История](#nav-история) · [Правила навигации](#nav-правила-навигации)

<a id="nav-реестр-проблем"></a>

## Реестр проблем

- [Открытые проблемы](open-issues.md) — актуальные ошибки и ограничения, требующие работы.
- [Решённые проблемы](resolved-issues.md) — подтверждённые исправления с датами, ссылками и результатами проверки.
- [Аудит после 0.7.7](audit-0.7.7.md) — приоритеты, локальные проверки и протокол повторного подключения Hy2 на телефоне.

<a id="nav-действующие-инструкции"></a>

## Действующие инструкции

- [Быстрый старт](../README.md), [установка и обновление](installation.md), [установка Ubuntu](linux-installation.md).
- [Подписки и профили](user-guide.md#подписки-и-профили), [раздельное туннелирование](user-guide.md#раздельное-туннелирование), [рекламный фильтр](user-guide.md#рекламный-фильтр), [диагностика](user-guide.md#проверка-серверов-и-диагностика).
- [Архитектура](architecture.md), [сборка и публикация](build-and-release.md), [история изменений](../CHANGELOG.md), [безопасность](../SECURITY.md).
- [Проверки Android](android-release-validation.md), [протоколы и управление](android-controls-and-protocols.md), [диагностика Hy2 в мобильной сети](android-hy2-mobile-diagnostics.md), [история ошибок Android](android-crash-history.md), [проверки Windows](windows-tun-validation.md).
- [Границы AWG](amneziawg-support-review.md), [интеграция](amneziawg-integration.md), [ручной сценарий](awg-manual-validation.md).
- [Открытые задачи (TODO)](TODO.md), [план проекта](development-plan.md), [план Android](android-development-plan.md), [план Linux](linux-development-plan.md). PDF Android-плана — исторический экспорт; актуальный статус ведётся в Markdown.
- [Подготовка к стабильному 0.8.0](release-readiness-0.8.0.md): базовая версия, приоритеты аудита и ручные проверки.

<a id="nav-архитектура-и-системные-проверки"></a>

## Архитектура и системные проверки

- [Аудит производительности и ресурсов 0.7.7](audit-performance-0.7.7.md).
- [0.7.7-recovery.1: жизненный цикл сокетов и отчёты Android](release-0.7.7-recovery.1.md).
- [0.7.7-travel.2: исключения раздельного туннелирования и реклама](release-0.7.7-travel.2.md).
- [Android 0.7.7-travel.1: журнал смен сетей](release-0.7.7-travel.1.md).

- ADR: [Xray](adr/0001-xray-runtime.md), [Windows kill switch](adr/0002-windows-kill-switch.md), [Linux](adr/0003-linux-platform-boundaries.md).
- Linux: [защита](linux-protection-stage.md), [системный VPN](linux-vpn-stage.md), [runtime](linux-runtime-stage.md), [VM](linux-vm-testing.md), [первый этап](linux-first-stage.md).
- Интерфейс: [значок Windows](windows-taskbar-icon-investigation.md), [проверки UI](ui-updates-validation.md), [Windows 0.7.6-ui.1](windows-0.7.6-ui.1-local.md), [0.7.6-ui.2](windows-0.7.6-ui.2-local.md).

<a id="nav-история"></a>

## История

- [Предварительный выпуск 0.7.7-audit.3](release-0.7.7-audit.3.md): исправления после независимого аудита, Android/Windows/Linux.
- [Предварительный выпуск 0.7.7-filter.2](release-0.7.7-filter.2.md): локальная дополнительная блокировка рекламы по приложениям Android.
- [Предварительный выпуск 0.7.7-compat.2](release-0.7.7-compat.2.md): 32-битный значок Windows и единый сетевой журнал.
- [Предварительный выпуск 0.7.7-filter.1](release-0.7.7-filter.1.md): единый рекламный фильтр.
- [Предварительный выпуск 0.7.7-update.2](release-0.7.7-update.2.md).
- [Предварительный выпуск 0.7.7-update.1](release-0.7.7-update.1.md).

- [Android 0.7.3](release-0.7.3-android.md), [портирование настольных систем 0.7.3](desktop-0.7.3-porting.md).
- [Windows KS 0.7.6-ks.1](release-0.7.6-ks.1-windows.md), [Android 0.7.2](release-0.7.2-android.md), [Android 0.6.19](release-0.6.19-android.md).
- [Android 0.6.20](release-0.6.20-android.md), [Android 0.6.5](release-0.6.5-android.md), [Android 0.6.6](release-0.6.6-android.md), [Windows 0.6.8 / Android и Linux 0.6.7](release-0.6.8-windows-0.6.7-mobile-linux.md), [Windows 0.6.7](windows-0.6.7-test.md).
- Общие релизы — [0.7.6](release-0.7.6.md), [0.7.5](release-0.7.5.md), [0.7.3](release-0.7.3.md), [0.7.1](release-0.7.1.md), [0.6.18](release-0.6.18.md), [0.6.13](release-0.6.13.md), [0.6.12](release-0.6.12.md), [0.6.10](release-0.6.10.md), [0.6.9](release-0.6.9.md), [0.6.4](release-0.6.4.md), [0.6.3](release-0.6.3.md), [0.6.2](release-0.6.2.md), [0.6.1](release-0.6.1.md), [0.5.13](release-0.5.13.md).
- [Windows 0.6.11](release-0.6.11-windows.md) снят из-за сбоя автообновления.
- Linux: [отзывы 0.7.4](linux-0.7.4-feedback.md), [0.6.6](release-0.6.6-linux.md), [VM 0.6.6](linux-0.6.6-validation.md), [0.6.5](linux-0.6.5-validation.md), [0.6.0](release-0.6.0-linux.md).
- Другие прогоны: [Windows 0.6.5](windows-0.6.5-validation.md), [восстановление](controls-recovery-validation.md), [Android 0.5.20](android-0.5.20-api27-test.md), [0.5.21](android-0.5.21-network-validation.md), [0.5.22](android-0.5.22-probe-diagnostics.md), [обмен AWG 0.5.23](awg-sharing-0.5.23-test.md).

<a id="nav-правила-навигации"></a>

## Правила навигации

В объёмных руководствах и отчётах используется оглавление с постоянными якорями. При добавлении раздела обновляйте оглавление; уже опубликованные ID якорей не меняйте. В реестрах проблем идентификатор `DT-NNN` сохраняется при переносе записи в решённые. Новую версию в CHANGELOG добавляйте вместе со ссылкой в указателе версий. Коротким заметкам отдельное оглавление не требуется.
