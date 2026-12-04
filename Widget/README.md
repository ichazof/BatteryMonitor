# Карточка BatteryMonitor для Win + W

Карточка устанавливается отдельно от BatteryMonitor. Она показывает выбранные в приложении устройства, используя уже полученные показания из локального канала. Запустите основной BatteryMonitor, чтобы карточка могла получать данные.

## Установка

Нужны Windows 11 x64, .NET 10 Runtime x64 и Windows App Runtime 2.7.0 или новее в ветке 2.x. Локальный тестовый пакет требует [режим разработчика Windows](https://learn.microsoft.com/windows/advanced-settings/developer-mode).

1. Для локально подписанного пакета добавьте [публичный сертификат](../artifacts/windows-widget/BatteryMonitor-Widget.cer) в **Локальный компьютер → Доверенные лица**. Для этого нужны права администратора. [Подпись тестового MSIX](https://learn.microsoft.com/windows/msix/package/sign-msix-package-guide)
2. Откройте [BatteryMonitor-Widget-x64.msix](../artifacts/windows-widget/BatteryMonitor-Widget-x64.msix) и установите пакет.
3. Нажмите **Win + W → «+»**, выберите **BatteryMonitor** и нажмите **«Добавить мини-приложение»**.

Если после включения режима разработчика карточка не появилась, завершите процессы `WidgetBoard.exe` и `WidgetService.exe` через Диспетчер задач, затем снова откройте **Win + W**. Чтобы убрать карточку, открепите её в панели. Пакет можно удалить отдельно через «Установленные приложения».

## Сборка пакета

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Widget\Build-Package.ps1
```

Для подписи укажите `-SigningCertificateThumbprint` сертификата с субъектом `CN=BatteryMonitor`. Скрипт собирает только пакет карточки, основное приложение собирается из каталога `Installer`.
