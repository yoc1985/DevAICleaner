# Aceptación de carpetas en la Papelera de Windows

El kit prepara datos sintéticos y comprueba rutas, estructura y bytes. **No envía nada a la Papelera ni restaura elementos.** La aceptación requiere dos sesiones desechables independientes: restauración nativa y rechazo intacto. Un recibo, una comprobación previa o el control local no son aceptación.

## 1. Preparar una sesión aislada

1. En el host, ejecute `Get-FolderRecycleLabHost.ps1` en Windows PowerShell de 64 bits, sin elevar. Solo `CandidateOnly` justifica probar el arranque en ese host; no confirma que el invitado funcione. Si no está disponible, use otro host ya autorizado con Windows Sandbox operativo. No habilite características ni cambie políticas para esta prueba.
2. Use una carpeta nueva de intercambio con **solo** `Invoke-FolderRecycleLab.ps1`, una distribución local ya disponible del SDK .NET x64 `11.0.100` (`sdk\dotnet.exe`, `sdk\sdk\11.0.100\`, `sdk\packs\` con los paquetes de referencia de `net10.0` y los componentes de ejecución de esa distribución), y, para la aceptación, el paquete autocontenido del adaptador de carpetas verificado por separado. Registre su revisión y hash. No incluya el repositorio de trabajo, perfiles, archivos personales ni credenciales; no use enlaces. No instale ni descargue nada. Si falta el SDK o el paquete aprobado, deténgase en la comprobación previa disponible.
3. En una copia de `FolderRecycleLab.wsb`, fuera de la carpeta de intercambio, cambie solo `HostFolder` a la ruta absoluta de esa carpeta. Compruebe `Networking` y `ClipboardRedirection` en `Disable`, un único montaje con `ReadOnly=true` en `C:\FolderRecycleInput`, y ninguna orden de inicio. Abra **esa copia** en el host, no Windows Sandbox con sus opciones predeterminadas. Si falla el arranque con este aislamiento, no lo relaje. No mapee otras carpetas ni use cuentas adicionales.
4. Dentro de la ventana nueva de Sandbox, abra `powershell.exe -NoLogo -NoProfile` (64 bits). Si la política vigente bloquea el script revisado, deténgase sin cambiarla. El kit verifica la ubicación, la cuenta predeterminada de Sandbox, el volumen NTFS fijo y dos rutas del SDK. **Esto no certifica el aislamiento:** verifique la configuración y que toda interacción con la Papelera sea en la ventana invitada. No use la Papelera ni los perfiles del host.

```powershell
$lab = 'C:\FolderRecycleInput\Invoke-FolderRecycleLab.ps1'
& $lab -Phase Preflight
$run = & $lab -Phase New
$run | Format-List
& $lab -Phase Seal -RunId $run.RunId | Format-List
& $lab -Phase Before -RunId $run.RunId | Format-List
```

`New` crea un proyecto de prueba y su vecino en `C:\FolderRecycleRuns\lab-<RunId>\project`. Usa el SDK del montaje solo para generar los artefactos `obj` sin red ni paquetes externos; no ejecuta el producto. Si un paso falla o el producto no reconoce ambas carpetas sin relajar controles, deténgase. No reutilice un `RunId` ni edite la línea base.

## 2. Observar la restauración

1. Use la entrada de prueba del adaptador **ya verificado** sin habilitar una acción pública. Limite la revisión a `$run.Project`, con preferencias exclusivas de prueba. Seleccione únicamente `$run.Original` (`obj`); deje `$run.Neighbor` (`neighbor\obj`) sin seleccionar. Confirme solo **Enviar a la Papelera**, no eliminación definitiva. Registre la ruta original, la selección y el resultado del adaptador. La confirmación debe advertir que un descendiente que llegue entre la última comprobación y la entrega a Windows puede ir a la Papelera. No provoque esa situación.
2. Antes de restaurar, `& $lab -Phase Absent -RunId $run.RunId | Format-List` debe mostrar `ORIGINAL_ABSENT_ONLY`. Comprueba que desapareció únicamente `obj` y que todo lo demás coincide con la línea base.
3. En el Explorador **del invitado** abra su Papelera. Identifique **un único** elemento `obj` cuya columna **Ubicación original** sea exactamente `$run.Project` (incluye el `RunId`). Si no es único, no hay ubicación comprobable o Windows ofrece reemplazar un destino, deténgase. Use la opción visible **Restaurar** solo para ese elemento. No vacíe la Papelera, no use «Restaurar todos» ni mueva archivos a mano.
4. `& $lab -Phase Restored -RunId $run.RunId | Format-List` debe mostrar `RESTORED_SHAPE_ONLY` con el mismo `RunId` y `BaselineSha256` que `Before` y `Absent`. Verifica la raíz exacta, nombres (incluidas mayúsculas), carpetas vacías, tamaños y SHA-256 de los archivos, con fuente y vecino intactos. Se comprueba el contenido normal de los archivos, no ACL, metadatos ni flujos alternativos.

## 3. Observar el rechazo

Cierre el invitado y abra uno nuevo con la misma configuración. Repita `New`, `Seal` y `Before`. Use el caso de rechazo determinista aprobado con ese adaptador (por ejemplo, una denegación explícita de autorización ya vigente al invocar el adaptador). Registre su motivo y que no hubo alternativa permanente; cerrar el diálogo sin invocar el adaptador no cuenta. No cambie ajustes del sistema, no simule carreras ni haga una restauración en esta sesión. Ejecute `& $lab -Phase Refused -RunId $run.RunId | Format-List`: `REFUSAL_SHAPE_ONLY` confirma que el original, la fuente y el vecino siguen intactos.

**Criterio final:** conserve en el informe el resultado del adaptador, las observaciones ordenadas del mismo `RunId` por sesión y la identificación del elemento restaurado. Las etiquetas `*_ONLY` son comprobaciones del sistema de archivos, no prueban por sí solas la operación de Windows. Anote los resultados desde la consola del invitado sin portapapeles ni exportación por montaje. Cierre Sandbox para descartar la sesión.

### Control sin invitado

En Windows PowerShell de 64 bits, ejecute `Test-FolderRecycleLab.ps1` solo con `TMPDIR` apuntando a una carpeta de trabajo sintética, nueva y exclusiva `ingenium-XXXXXXXX` en NTFS fijo fuera del volumen del sistema. Deja los datos de prueba en ese directorio. Usa renombres locales simulados y no toca ninguna Papelera; `CONTROL_ASSERTIONS_OK` valida los predicados, no el adaptador.
