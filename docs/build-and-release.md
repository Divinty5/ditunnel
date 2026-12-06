# Сборка и публикация

Номера выпусков по платформам заданы в `Directory.Build.props`. Android versionCode задан в `src/DiTunnel.Android/DiTunnel.Android.csproj`. Версии SDK и нативных компонентов закреплены в `global.json` и `eng/`.

## Разработка и тесты

После установки SDK и workloads выполните `dotnet restore` и `dotnet test DiTunnel.sln`. На Windows `./scripts/Start-DiTunnel.ps1` подготавливает закреплённые нативные компоненты и запускает приложение из исходников. Для тестирования нативных частей есть `./scripts/Build-AmneziaWG.ps1 -Test` и `./scripts/Build-ShellIcon.ps1 -Test`.

## Windows

Нужны .NET SDK из global.json, C++ Build Tools x64 и CMake 3.21+ для ShellIcon, Go из manifests и **Inno Setup 6.7+**. Из корня PowerShell:

```powershell
./scripts/Build-WindowsInstaller.ps1
```

`-CompilerPath` задаёт путь ISCC.exe. Скрипт создаёт `artifacts/installer/Di-Tunnel-<версия>-Setup-x64.exe` и `.exe.sha256`. Inno Setup использует сплошное сжатие LZMA2/ultra64 и исключает два файла отладочных символов графических библиотек. Оформление и выбор языка определяются файлами `.iss` в `installer/`. Установщик выпускается без подписи Authenticode.

## Android

Для сборки в PowerShell нужен подготовленный каталог `$androidRoot` с `dotnet/dotnet.exe` и workload `android`, SDK API 36 и build-tools 36.0.0 в `android-sdk`, нативным мостом AWG в `amneziawg/native` и архивом `libxray/<версия>/libxray-android/libXray.aar`. Версии нативных компонентов заданы в `eng/android-runtime.json`. Также нужны JDK и `python` версии 3.8 или новее в `PATH`. Пакет рассчитан на `android-arm64`, минимум API 27. Окружение можно разместить в игнорируемой папке `.tools/android-build-local`.

Для Android 0.7.3 закреплён libXray v26.11.9: архив проверяется по manifest, распакованный AAR — по SHA-256 в проекте Android. Путь штатной локальной сборки читается из manifest. Сохраняйте отдельную установку старого runtime при воспроизведении прежних APK. Для общего 0.7.3 Xray 26.11.9 закреплён и на Windows/Linux; особенности переноса описаны в [документе Windows/Linux](desktop-0.7.3-porting.md).

Из корня репозитория укажите путь к JDK в `$javaSdkDirectory` и выполните команды. Архив Xray подготавливает GeoSite, а полная база стран GeoIP закреплена независимо в `eng/country-geoip-version.json`: свежие архивы Xray могут содержать только часть стран. Скрипты Android проверяют SHA-256 базы и сохраняют её в игнорируемом `.tools/country-geoip/<версия>`.

```powershell
./scripts/Install-Xray.ps1 -ManifestPath ./eng/xray-android-geodata-version.json
./scripts/Install-CountryGeoIp.ps1
./scripts/Build-Android.ps1 -AndroidRoot $androidRoot -JavaSdkDirectory $javaSdkDirectory
```

Проект Android сжимает исполняемые ELF-библиотеки в промежуточном Release APK перед выравниванием и подписью. Хранилище сборок .NET, кэш и конфигурация среды выполнения остаются в APK без ZIP-сжатия. `Build-Android.ps1` подписывает Release APK существующим ключом, проверяет сертификат и сохраняет один итоговый APK с `.sha256` в `<AndroidRoot>/releases`. По умолчанию конфигурация подписи читается из `<AndroidRoot>/signing/signing.local.json`. Другой путь можно передать через `-SigningConfig`.

В JSON укажите `KeyStore`, `KeyAlias`, `StorePasswordFile`, `KeyPasswordFile` и `CertificateSha256` (64 шестнадцатеричных символа). Относительные пути к хранилищу ключей и файлам паролей отсчитываются от каталога JSON.

Для проверки готового APK запустите `scripts/Test-AndroidApk.ps1` на том же коммите, с которого собран пакет.

```powershell
./scripts/Test-AndroidApk.ps1 -Apk $releaseApk -BuildTools $androidBuildTools `
    -SigningCertificateSha256 $releaseCertificateSha256 -RequireCompressedNativeLibraries
```

`$androidBuildTools` указывает на каталог SDK `build-tools/36.0.0`, а `$releaseCertificateSha256` содержит отпечаток известного релизного сертификата. Скрипт проверяет подпись и сертификат, application ID, версию, versionCode, minSdk, targetSdk, ABI arm64-v8a, файлы runtime и выравнивание APK. Если нужно выровнять пакет, выполните `zipalign -P 16 4` на APK без подписи, затем подпишите полученный файл. Для проверки устройства через ADB нужен отдельный запуск.

## Linux

Сборка на Linux amd64, включая WSL; зависимости — в [инструкции](linux-installation.md).

```bash
python3 scripts/Build-LinuxPackage.py --test
```

`--runtime-directory` позволяет переиспользовать проверенный runtime. Тесты получают его через `DITUNNEL_TEST_XRAY`. Упаковка идёт во временной Linux-папке для сохранения Unix-прав и жёстких ссылок на WSL. Одинаковые файлы интерфейса и службы упаковываются один раз. Для DEB используется XZ уровня 9 в режиме extreme с одним потоком. Скрипт создаёт `.deb`, нативный ELF-установщик `.run` с тем же пакетом внутри, ZIP с правами запуска и контрольные суммы в `artifacts/linux/release`. Для лаунчера нужен Go из закреплённого Linux toolchain (в PATH либо в DITUNNEL_LINUX_CACHE); системные пакеты при сборке не устанавливаются. Путь можно задать через `--output` внутри репозитория, чтобы тесты находили `Directory.Build.props`. `Test-LinuxPackage.py` проверяет версию, SHA-256, ELF, права файлов, жёсткие ссылки, разрешённые D-Bus операции и синтаксис сценариев пакета. Для проверки встроенного пакета запустите `.run` с аргументом `--verify`.

## GitHub

Название выпуска указывается только в заголовке GitHub Release. Описание не должно повторять его заголовком H1 или отдельной строкой. Если заметки подготовлены из `docs/release-*.md`, сохраните заголовок в документе, но удалите его и следующие пустые строки из отдельного текста для `--notes-file`. Перед публикацией проверьте заголовок и первый абзац описания в черновике.

Для предварительного общего 0.7.3 использованы локально собранные и проверенные пакеты. Файлы workflows в текущем дереве отключены; отправка тега сама по себе не собирает пакеты. Сначала фиксируют исходники и документацию, проверяют версии и SHA-256 всех пакетов, затем создают черновик GitHub Release и загружают готовые файлы. После проверки состава черновик публикуют с признаком **pre-release**, без назначения Latest.

Предрелиз использует тег `v0.7.3` и платформенные версии 0.7.3. APK имеет versionCode 70008, превышающий crash.4. В выпуск входят Windows EXE, Android APK, Linux DEB и RUN, а также четыре отдельных файла SHA-256. Контрольные суммы загруженных файлов сверяют с локальными. Автообновление пропускает предварительные выпуски; ссылки ручной установки находятся в README и описании выпуска.

## Файлы для автообновления

Чтобы Di-Tunnel предложил обновление, опубликуйте стабильный GitHub Release с тегом `vX.Y.Z`. Для каждой выпускаемой платформы добавьте пакет с точным именем и отдельный файл с тем же именем и суффиксом `.sha256`. Внутри файла контрольной суммы указываются SHA-256 и имя пакета.

| Платформа | Пакет |
| --- | --- |
| Windows x64 | `Di-Tunnel-X.Y.Z-Setup-x64.exe` |
| Android ARM64 | `Di-Tunnel-X.Y.Z-arm64.apk` с прежней релизной подписью |
| Ubuntu amd64 | `Di-Tunnel-X.Y.Z-linux-amd64.deb` |

Для ручной установки на Ubuntu можно также опубликовать `Di-Tunnel-X.Y.Z-linux-amd64.run` и его `.sha256`.

## Порядок выпуска

1. Обновить версии выбранных платформ, CHANGELOG, README и матрицы. Исторические отчёты сохранить.
2. Запустить сборку и проверки для выбранного коммита. Сверить `source-commit.txt` в артефактах с этим коммитом. Проверить имена и SHA-256 публикуемых файлов через `scripts/Test-ReleaseAssets.ps1`, передав только нужные параметры из `-WindowsInstaller`, `-AndroidApk`, `-LinuxDeb`, `-LinuxRun`.
3. Создать тег `v<версия>` на этом коммите, если его ещё нет. Создать черновик релиза с пакетами выбранных платформ и их `.sha256`. Проверить имена, размеры и SHA-256 загруженных файлов и опубликовать выпуск вручную.
4. Проверить публичные ссылки и выбор пакетов для обновлённых платформ. Номер в имени файла должен совпадать с тегом.
5. При изменении диагностики сверить короткое сообщение и поля отчёта на Windows, Android и Linux. Одинаковый этап и причина дают одинаковый текст. При повторной проверке отчёт должен соответствовать текущей попытке, в том числе при переходе от успеха к ошибке.

Пакеты включают runtime. Linux GUI и служба обновляются одним пакетом, версия протокола службы — 4.

Для отдельной локальной проверки без изменения опубликованных платформенных версий поддерживается `Build-LinuxPackage.py --version 0.7.4`. Та же версия передаётся в MSBuild и в `Test-LinuxPackage.py --expected-version 0.7.4`. Самопроверка `.run --verify` только проверяет встроенный пакет: не показывает диалоги и не запускает apt/polkit. Лаунчер проверяет размер/имя/хеш полезной нагрузки, не вызывает shell и запрещает apt удалять пакеты.
