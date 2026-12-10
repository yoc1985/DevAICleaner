# Calificar carpetas en la Papelera de Windows

**Solo laboratorio.** El paquete prepara y revisa una carpeta sintética. Solo `--recycle` solicita una acción y solo un operador en un invitado desechable autorizado puede confirmarla. No hay entrada pública, eliminación definitiva, restauración automatizada ni uso de la Papelera del host. Compilar, registrar una admisión simulada o recibir un resultado del adaptador no equivale a calificar Windows.

## 1. Preparar en el host, sin ejecutar el adaptador nativo

Desde la raíz del árbol de trabajo limpio y confirmado, en Windows PowerShell de 64 bits, sin elevar:

```powershell
$kit = '.\tests\fixtures\folder-recycle-lab'
# TMPDIR inicial: raíz de trabajo aprobada, en NTFS fijo fuera del volumen del sistema.
$env:TMPDIR = python -c "import os,tempfile; print(tempfile.mkdtemp(prefix='ingenium-',dir=os.environ['TMPDIR']))"
powershell.exe -NoLogo -NoProfile -NonInteractive -File "$kit\Pack-FolderRecycleGuest.ps1" -SdkRoot 'C:\Program Files\dotnet'
```

Use solo componentes locales Microsoft x64 ya disponibles: SDK `11.0.100`, host `11.0.0`, runtimes .NET `10.0.15`/`11.0.0` y paquetes de referencia `10.0.15` de .NET, Windows Desktop y ASP.NET Core. No instale ni descargue nada. El restaurador del paquete no tiene fuentes NuGet. El controlador se compila como variante de la asamblea de pruebas amiga, sin xUnit ni otros archivos de prueba. Se ejecuta con el runtime incluido en el montaje; no necesita instalar .NET en el invitado.

Revise la revisión y el hash de `stage.sha256` y verifique los archivos antes de usar el paquete. El montaje `input` contiene solo `Invoke-FolderRecycleLab.ps1`, `adapter` y `sdk`: no el repositorio, cachés, perfiles, archivos personales ni credenciales. Mantenga el manifiesto y `FolderRecycleLab.wsb` **fuera** de `input`. Use solo la copia generada con un montaje `ReadOnly=true` en `C:\FolderRecycleInput`, Protected Client habilitado, red y redirecciones deshabilitadas y sin orden de inicio. No agregue montajes ni cambie políticas.

`Get-FolderRecycleLabHost.ps1` es un diagnóstico de solo lectura: `CandidateOnly` no confirma que Sandbox arranque. Si el host no tiene un invitado autorizado que pueda iniciar con este aislamiento, deténgase. No use la configuración por defecto ni habilite características para esta prueba.

## 2. Revisar una carpeta dentro del invitado

En un Sandbox nuevo y revisado, abra `powershell.exe -NoLogo -NoProfile` de 64 bits, sin elevar. Si la política bloquea el script, deténgase sin cambiarla. El kit comprueba la ubicación de entrada, la unidad del sistema, el nombre de cuenta previsto, NTFS ordinario y el SDK; **no certifica** que esté en un invitado. El operador debe verificar la ventana y el aislamiento.

```powershell
$lab = 'C:\FolderRecycleInput\Invoke-FolderRecycleLab.ps1'
$dotnet = 'C:\FolderRecycleInput\sdk\dotnet.exe'
$driver = 'C:\FolderRecycleInput\adapter\DevAICleaner.Scan.Tests.dll'
& $lab -Phase Preflight
$run = & $lab -Phase New -Kind obj  # Para calificar bin, use -Kind bin en otra sesión nueva.
$run | Format-List
& $lab -Phase Seal -RunId $run.RunId | Format-List
& $lab -Phase Before -RunId $run.RunId | Format-List
& $dotnet $driver $run.RunId  # REVIEW_READY_NO_ACTION; detenerse si no aparece
```

| Caso | Qué crea `New` y qué se marca |
|---|---|
| `obj` | Solo `restore` para `project` y el vecino. Solo se marca `project\obj` con cinco artefactos de restauración. |
| `bin` | Restauración previa y compilaciones `Debug` y `Release` para la biblioteca `project`. Solo se marca `project\bin`. El `project\obj` contiene intermediarios y no califica como `obj` de solo restauración. El vecino está fuera de `project` para no entrar en la compilación. |

Cada proyecto objetivo tiene un repositorio Git sintético con `HEAD` simbólico a `refs/heads/main`, un commit y árbol vacío, e índice v2 vacío. Los archivos de la prueba no están rastreados. El escáner busca la carpeta mediante la inspección habitual y vuelve a comprobar índice, `HEAD`, árbol, identidad y política para admitirla. Un directorio llamado `obj` o `bin` no basta. No edite el árbol o los registros, no use otra ruta y no reutilice el `RunId`.

## 3. Calificar la restauración

1. Solo en la consola interactiva del invitado, ejecute `& $dotnet $driver $run.RunId --recycle`. Revise el `RunId`, la ruta exacta, la carpeta vecina sin marcar y los avisos. Escriba `PAPELERA` y presione Entrar **solo** si acepta mover la carpeta completa a la Papelera; Esc cancela. Un descendiente agregado tras la comprobación final puede ir también a la Papelera. No provoque esa situación. No responda afirmativamente a avisos de Windows de eliminación definitiva, reemplazo o elevación. No hay alternativa permanente.
2. Registre `ADAPTER_RESULT` y su detalle. Solo `Recycled` permite continuar. No reintente si la revisión caduca o el resultado es incierto. `& $lab -Phase Absent -RunId $run.RunId | Format-List` debe mostrar `ORIGINAL_ABSENT_ONLY`: solo falta el objetivo.
3. En el Explorador **del invitado**, identifique un único elemento cuyo nombre coincida con el objetivo y cuya columna **Ubicación original** sea exactamente `$run.Project`. Si no es único, la ubicación no se puede comprobar o se ofrece reemplazar un destino, deténgase. Use **Restaurar** solo para ese elemento. No vacíe la Papelera, no use «Restaurar todos» ni mueva archivos a mano.
4. `& $lab -Phase Restored -RunId $run.RunId | Format-List` debe mostrar `RESTORED_SHAPE_ONLY` con el mismo `RunId` y `BaselineSha256`. Comprueba ruta y nombres exactos, estructura (incluidas las carpetas vacías), tamaños y SHA-256 de los archivos, con fuente y vecino intactos. No comprueba ACL, otros metadatos ni flujos alternativos.

## 4. Calificar el rechazo nativo por separado

Use otra sesión nueva donde exista una condición de rechazo nativo **ya autorizada y comprobable**, por ejemplo una Papelera no disponible con configuración legible. No cambie la configuración del host ni del invitado para crearla. Si no tiene esa sesión, el rechazo nativo queda pendiente.

Repita `New`, `Seal` y `Before` y use la misma entrada `--recycle` con confirmación humana de **solo Papelera**. Requiera `RefusedOriginalVerified`, registre el detalle y la etapa real del rechazo, y verifique `& $lab -Phase Refused -RunId $run.RunId | Format-List`. `REFUSAL_SHAPE_ONLY` debe coincidir con la línea base. Un rechazo nativo previo a Shell no es evidencia de un veto de callback. `NotHandedOff` por Esc, caducidad o revisión no admitida tampoco califica el rechazo nativo.

Conserve por separado el informe de cada caso (`obj`, `bin`, rechazo): revisión/hash de paquete, compilación de Windows, `RunId`, resultados y observaciones ordenadas, y la ubicación del elemento restaurado cuando corresponda. Las etiquetas `*_ONLY` no prueban una operación de Shell. Tome notas sin portapapeles ni exportación por montaje; cierre el invitado para descartar la sesión.

## Control sin invitado

Ejecute `Test-FolderRecycleLab.ps1` en Windows PowerShell de 64 bits con un `TMPDIR` sintético nuevo `ingenium-XXXXXXXX` fuera del volumen del sistema. Para el paquete, ejecute también `Test-FolderRecycleGuestPackage.ps1 -Stage <ruta-absoluta-al-input>` con **otro** `TMPDIR` nuevo. Este último verifica hashes y montaje, muestra el rechazo temprano del host y prueba preparación y admisión de ambos tipos con transporte de registro. Ningún control toca la Papelera. `RECORDED_ADMISSION_ONLY` no es consentimiento ni recibo real.
