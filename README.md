# Farm Helpers — Gustavo y Valentina (HectorMods)

Mod de Stardew Valley en desarrollo: Gustavo (argentino) riega y cosecha
cultivos planta por planta; Valentina (mexicana) recoge productos de
animales, los acaricia y abre/cierra los corrales; Gustavo también llena
el agua de la mascota. Trabajan todos los días y cobran por tarea
(+50% en días especiales). Versión 0.6.0.

## Cómo compilar con GitHub Actions

1. Creá un repositorio nuevo en GitHub llamado **FarmHelpers**
   (puede ser privado).
2. Subí **todo el contenido de esta carpeta** al repositorio, manteniendo
   la estructura: la carpeta `.github` tiene que quedar en la raíz del repo
   (si subís el zip, descomprimilo antes; GitHub no lee zips).
   Ojo: al subir archivos desde la web, la carpeta `.github` a veces se
   omite si arrastrás todo junto; verificá que exista
   `.github/workflows/build.yml` en el repo.
3. Andá a la pestaña **Actions** del repositorio. El workflow
   "Build Farm Helpers" se ejecuta solo al subir (push), o con el botón
   **Run workflow**.
4. Cuando termine en verde, entrá a esa ejecución y descargá el artifact
   **FarmHelpers-0.1.0**. Adentro está `FarmHelpers-0.1.0.zip`.
5. Descomprimí ese zip y copiá la carpeta
   `Farm Helpers - Gustavo and Valentina` dentro de la carpeta `Mods`
   de SMAPI en tu Android.
6. Abrí el juego: con `PrototypeMode: true` en `config.json`, Gustavo
   debería aparecer en la granja a las 7:00 (todos los días) y regar
   cultivos secos uno por uno, demorado.

Si la compilación sale en rojo, abrí el paso que falló, copiá el error
y pasáselo a Chiqui para corregirlo.

## Estructura

- `src/` — código C# del mod.
- `mod/` — manifest, config, i18n y assets que van en la carpeta instalable.
- `.github/workflows/build.yml` — compilación automática con los
  reference assemblies de la comunidad (StardewModders/mod-reference-assemblies,
  tag SDV1.6.15-SMAPI4.4.0).
