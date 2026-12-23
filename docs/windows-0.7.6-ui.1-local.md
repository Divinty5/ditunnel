# Windows 0.7.6-ui.1 — локальная диагностическая сборка

Основана на 0.7.6-ks.1. Android и номер стабильного релиза не изменены.

- Временно отключена специальная интеграция с Explorer для проверки гипотезы о зависании. Обычная иконка окна и трея остаётся динамической; закреплённая иконка панели задач может остаться статичной. Это не окончательное решение.
- Восстановление сохранённого полноэкранного состояния в Windows переводит окно в maximized; не затрагивает Linux. Неизменившиеся свойства меню трея не передаются повторно.
- Журнал сохраняет снимок состояния вне общей блокировки. Тест имитирует медленную запись и проверяет, что запись события и формирование отчёта не блокируются.
- Windows heartbeat фиксирует отсутствие ответа потока UI от 5 секунд и восстановление. В отчёте только время, длительность и последнее зарегистрированное состояние VPN; дампы памяти и значения аргументов не собираются. При принудительном завершении длительность — нижняя оценка. Полная блокировка ОС либо выключение до записи могут не попасть в историю; стек потоков не собирается.
- Публикация, обновление основного ПК, изменения сервера и VPN не выполнялись.

## VM smoke test, 2026-12-23

Installed the exact local 0.7.6-ui.1 Windows x64 package on DiTunnel-Win11-KS. Spanish AWG3-ES-443 with Kill Switch connected and was still connected when the VM session resumed several hours later. Restore and maximize worked while connected; the caption buttons remained visible. Tray context menu opened; Disconnect completed and tray icon changed color. The taskbar icon was static. Settings > Diagnostics > Error report reported successful copying. The close button opened its normal dialog, Hide to tray hid the window, Open Di-Tunnel restored it, and Exit via tray removed the window and icon. No UI freeze reproduced in this smoke test. Watchdog detection/recovery and slow journal writes covered by automated tests; no deliberate hang injected into installed VM build. Core 401/401, App 290/290 after idle rerun. No release, no push, no host installation.
