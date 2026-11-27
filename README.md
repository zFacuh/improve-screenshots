# CapturaRápida

Herramienta nativa para Windows (C# / .NET 10 WinForms) para capturar pantalla con `Ctrl + Shift + S`, ajustar o reorganizar el recorte antes de confirmar, anotar, copiar al portapapeles o guardar.

## Características
- **Atajo global:** `Ctrl + Shift + S` (multi-monitor y soporte PerMonitorV2 DPI).
- **Reorganización del recorte:** mover el área seleccionada, redimensionar desde los 8 nodos o ajustar píxel a píxel con las flechas del teclado (`Shift + flechas` de a `10 px`).
- **Anotaciones rápidas:** lápiz, resaltador, flecha, marco y deshacer (`Ctrl + Z`).
- **Acciones:** Copiar al portapapeles (`Ctrl + C` / `Enter`) o guardar en `.png`/`.jpg` (`Ctrl + S`).
- **Segundo plano silencioso:** corre en la bandeja del sistema sin notificaciones emergentes, con opción de inicio automático con Windows.

## Compilación
```powershell
dotnet publish CapturaRapida.csproj -c Release -o dist --no-self-contained
```
