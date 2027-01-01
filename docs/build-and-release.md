# Сборка и публикация

Номера выпусков по платформам заданы в `Directory.Build.props`. Android versionCode задан в `src/DiTunnel.Android/DiTunnel.Android.csproj`. Версии SDK и нативных компонентов закреплены в `global.json` и `eng/`.

**Содержание**

[Разработка и тесты](#nav-разработка-и-тесты) · [Windows](#nav-windows) · [Android](#nav-android) · [Linux](#nav-linux) · [GitHub](#nav-github) · [Файлы для автообновления](#nav-файлы-для-автообновления) · [Порядок выпуска](#nav-порядок-выпуска)

<a id="nav-разработка-и-тесты"></a>

## Разработка и тесты

После установки SDK и workloads выполните `dotnet restore` и `dotnet test DiTunnel.sln`. На Windows `./scripts/Start-DiTunnel.ps1` подготавливает закреплённые нативные компоненты и запускает приложение из исходников. Для тестирования нативных частей есть `./scripts/Build-AmneziaWG.ps1 -Test` и `./scripts/Build-ShellIcon.ps1 -Test -Architecture x64` и `./scripts/Build-ShellIcon.ps1 -Test -Architecture x86`.

<a id="nav-windows"></a>

## Windows

Для 32-битного Windows см. [сборку x86](compatibility-32bit.md).

Нужны .NET SDK из global.json, C++ Build Tools x64 и CMake 3.21+ для ShellIcon, Go из manifests и **Inno Setup 6.7+**. Из корня PowerShell:

```powershell
./scripts/Build-WindowsInstaller.ps1
```

`-CompilerPath` задаёт путь ISCC.exe. Скрипт создаёт `artifacts/installer/Di-Tunnel-<версия>-Setup-x64.exe` и `.exe.sha256`. Inno Setup использует сплошное сжатие LZMA2/ultra64 и исключает два файла отладочных символов графических библиотек. Оформление и выбор языка определяются файлами `.iss` в `installer/`. Установщик выпускается без подписи Authenticode.

<a id="nav-android"></a>

## Android

Для ARM32 см. [сборку armeabi-v7a](compatibility-32bit.md). Штатная ARM64-сборка не меняется.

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

<a id="nav-linux"></a>

## Linux

Сборка на Linux amd64, включая WSL; зависимости — в [инструкции](linux-installation.md).

```bash
python3 scripts/Build-LinuxPackage.py --test
```

`--runtime-directory` позволяет переиспользовать проверенный runtime. Тесты получают его через `DITUNNEL_TEST_XRAY`. Упаковка идёт во временной Linux-папке для сохранения Unix-прав и жёстких ссылок на WSL. Одинаковые файлы интерфейса и службы упаковываются один раз. Для DEB используется XZ уровня 9 в режиме extreme с одним потоком. Скрипт создаёт `.deb`, нативный ELF-установщик `.run` с тем же пакетом внутри, ZIP с правами запуска и контрольные суммы в `artifacts/linux/release`. Для лаунчера нужен Go из закреплённого Linux toolchain (в PATH либо в DITUNNEL_LINUX_CACHE); системные пакеты при сборке не устанавливаются. Путь можно задать через `--output` внутри репозитория, чтобы тесты находили `Directory.Build.props`. `Test-LinuxPackage.py` проверяет версию, SHA-256, ELF, права файлов, жёсткие ссылки, разрешённые D-Bus операции и синтаксис сценариев пакета. Для проверки встроенного пакета запустите `.run` с аргументом `--verify`.

<a id="nav-github"></a>

## GitHub

Название выпуска указывается только в заголовке GitHub Release. Описание не должно повторять его заголовком H1 или отдельной строкой. Если заметки подготовлены из `docs/release-*.md`, сохраните заголовок в документе, но удалите его и следующие пустые строки из отдельного текста для `--notes-file`. Перед публикацией проверьте заголовок и первый абзац описания в черновике.

Раздел «Установка» в заметки к выпуску не включается. Инструкции по установке поддерживаются в [руководстве по установке](installation.md) и связанных руководствах для платформ.

Известные нерешённые проблемы ведите только в [open-issues.md](open-issues.md). В заметке GitHub Release размещайте одну актуальную ссылку: [Открытые проблемы](https://github.com/Divinty5/ditunnel/blob/main/docs/open-issues.md), без копирования списка. После исправления и проверки перенесите запись с тем же ID, датой, коммитом/версией и результатами в [resolved-issues.md](resolved-issues.md). Не закрывайте проблему только по успешной сборке или отсутствию повторения в коротком тесте. Исторические отчёты не переписывайте.

Workflow `Platform packages` запускается по тегам стабильных версий и пре-релизов, например `v0.7.6` и `v0.7.6-wi-fi.2`. Его также можно запустить вручную с `main`. Он собирает пакеты платформ, версия которых совпадает с версией выпуска. APK из CI имеет отдельную тестовую подпись. Для обновления у пользователей нужен APK с прежней релизной подписью.

В общий выпуск входят Windows EXE, Android APK, Linux DEB, RUN и ZIP установщика. У каждого пакета есть отдельный SHA-256. Стабильному выпуску назначают Latest. Промежуточный выпуск отмечают как **pre-release** и сохраняют Latest за стабильным выпуском.

<a id="nav-файлы-для-автообновления"></a>

## Файлы для автообновления

Di-Tunnel проверяет опубликованные выпуски с тегом `v<версия>`. Пре-релизы доступны после отключения флажка **Только релизные версии**. Для каждой платформы добавьте пакет с точным именем и отдельный файл с тем же именем и суффиксом `.sha256`. Внутри файла контрольной суммы указываются SHA-256 и имя пакета.

| Платформа | Пакет |
| --- | --- |
| Windows x64 | `Di-Tunnel-<версия>-Setup-x64.exe` |
| Android ARM64 | `Di-Tunnel-<версия>-arm64.apk` с прежней релизной подписью |
| Ubuntu amd64 | `Di-Tunnel-<версия>-linux-amd64.deb` |

Для ручной установки на Ubuntu можно также опубликовать `Di-Tunnel-<версия>-linux-amd64.run`, ZIP установщика и их `.sha256`. В именах файлов сохраняйте полную версию, например `0.7.6-wi-fi.2`.

<a id="nav-порядок-выпуска"></a>

## Порядок выпуска

1. Обновить версии выбранных платформ, CHANGELOG, README и матрицы. Исторические отчёты сохранить.
2. Запустить сборку и проверки для выбранного коммита. Сверить `source-commit.txt` в артефактах с этим коммитом. Проверить имена и SHA-256 публикуемых файлов через `scripts/Test-ReleaseAssets.ps1`, передав только нужные параметры из `-WindowsInstaller`, `-AndroidApk`, `-LinuxDeb`, `-LinuxRun`.
3. Создать тег `v<версия>` на этом коммите, если его ещё нет. Создать черновик релиза с пакетами выбранных платформ и их `.sha256`. Проверить имена, размеры и SHA-256 загруженных файлов и опубликовать выпуск вручную.
4. Проверить публичные ссылки и выбор пакетов для обновлённых платформ. Номер в имени файла должен совпадать с тегом.
5. При изменении диагностики сверить короткое сообщение и поля отчёта на Windows, Android и Linux. Одинаковый этап и причина дают одинаковый текст. При повторной проверке отчёт должен соответствовать текущей попытке, в том числе при переходе от успеха к ошибке.

Пакеты включают runtime. Linux GUI и служба обновляются одним пакетом, версия протокола службы — 4.

Для отдельной локальной проверки используйте `Build-LinuxPackage.py --version 0.7.6-wi-fi.2`. Та же версия передаётся в MSBuild и в `Test-LinuxPackage.py --expected-version 0.7.6-wi-fi.2`. В метаданных DEB пре-релиз получает ревизию `-1`, например `0.7.6-wi-fi.2-1`. Имя файла и версия в приложении сохраняют `0.7.6-wi-fi.2`. У стабильных пакетов поле `Version` совпадает с версией приложения. Самопроверка `.run --verify` сверяет размер и хеш встроенного пакета без запуска установки. Лаунчер запрещает apt удалять пакеты.

Чистая Linux-сборка сама загружает полную базу стран по закреплённому manifest и проверяет SHA-256; старый локальный кэш не требуется. Нативные тесты Xray используют `DITUNNEL_TEST_XRAY`, а без переопределения — runtime из manifest текущей платформы. На Linux установщик собирается закреплённым Go из подготовленного кэша.
