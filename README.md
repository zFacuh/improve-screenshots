# CapturaRápida

Herramienta nativa para Windows (C# / .NET 10 WinForms) para capturar pantalla con `Ctrl + Shift + S`, ajustar o reorganizar el recorte antes de confirmar, anotar, copiar al portapapeles o guardar.

## Características
- **Atajo global:** `Ctrl + Shift + S` (multi-monitor y soporte PerMonitorV2 DPI).
- **Reorganización del recorte:** mover el área seleccionada, redimensionar desde los 8 nodos o ajustar píxel a píxel con las flechas del teclado (`Shift + flechas` de a `10 px`).
- **Anotaciones rápidas:** lápiz, resaltador, flecha, marco y deshacer (`Ctrl + Z`).
- **Acciones:** Copiar al portapapeles (`Ctrl + C` / `Enter`) o guardar en `.png`/`.jpg` (`Ctrl + S`).
- **Métricas en pantalla (`Ctrl + Shift + M`):** panel arriba a la izquierda con FPS, delay de input (ms), uso y temperatura de CPU y GPU, VRAM y RAM. Los clics lo atraviesan y no roba el foco.
  - CPU: contador de Windows (igual que el Administrador de tareas). RAM: API de Windows.
  - GPU, temperatura de GPU y VRAM: NVML (viene con el driver de NVIDIA).
  - Temperatura de CPU: memoria compartida de MSI Afterburner (tiene que estar abierto).
  - FPS y delay de input de la app en primer plano: [PresentMon](https://github.com/GameTechDev/PresentMon) de Intel. Bajar `PresentMon-<versión>-x64.exe` a `tools/`; se copia solo al compilar. Los FPS se toman de la swapchain principal del juego (se ignoran ventanas ocultas y overlays). El delay de input es el que mide PresentMon (input → pantalla) cuando detecta input; si no, se estima como frame → pantalla + medio frame.
  - No se ve sobre juegos en pantalla completa exclusiva (sí en ventana o sin bordes).
- **Segundo plano silencioso:** corre en la bandeja del sistema sin notificaciones emergentes, con opción de inicio automático con Windows.

## Compilación
```powershell
dotnet publish CapturaRapida.csproj -c Release -o dist --no-self-contained
```
