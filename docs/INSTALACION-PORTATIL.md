# Instalación portátil de Desktop y MCP en Windows

Esta herramienta instala una distribución ya preparada en una **carpeta nueva**. No descarga el ZIP, no sustituye una versión anterior, no modifica el registro de Windows ni inicia los programas. La validación usó archivos sintéticos; no acredita el arranque de una versión publicada.

## Antes de comenzar

- Use Python 3.13 o posterior en Windows. Mantenga juntos los archivos de confianza [install_portable.py](../tools/install_portable.py) y [verify_distribution.py](../tools/verify_distribution.py).
- Obtenga el ZIP, un manifiesto de compilación de confianza **por separado** y la revisión esperada de 40 caracteres hexadecimales en minúsculas. No use el manifiesto extraído del propio ZIP como prueba de su origen.
- Use rutas absolutas en unidades NTFS locales fijas, sin enlaces ni redirecciones. La carpeta superior del destino debe existir y estar bajo su control exclusivo. No modifique las entradas durante la instalación.
- De forma predeterminada, el instalador no comprueba el inventario de .NET ni lee la entrada estándar. Puede consultar el inventario por separado o exigirlo al instalar.

## Comprobar los entornos de ejecución de .NET

MCP necesita una versión estable `10.0.x` de `Microsoft.NETCore.App` (.NET Runtime). Desktop necesita además una versión estable `10.0.x` de `Microsoft.WindowsDesktop.App` (Windows Desktop Runtime) bajo la misma raíz compartida. Los números de revisión no tienen que coincidir; las versiones preliminares no cuentan.

Desde la raíz del repositorio, use una copia de confianza de [check_portable_runtimes.py](../tools/check_portable_runtimes.py). En PowerShell, asigne a `$dotnet` la ruta absoluta de un `dotnet.exe` de Windows de confianza que corresponda a la arquitectura de la distribución. No combine inventarios de distintos hosts. Compruebe el código de salida del host **antes** de enviar el inventario al comprobador:

```powershell
$inventario = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0) { throw 'No se pudo obtener el inventario de .NET.' }

$codificacionAnterior = $OutputEncoding
try {
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $inventario | python -I -S -B tools/check_portable_runtimes.py
    $resultado = $LASTEXITCODE
} finally {
    $OutputEncoding = $codificacionAnterior
}
```

- **Código 0:** el inventario enumera los requisitos de MCP y Desktop.
- **Código 1:** al menos un requisito no figura o los entornos requeridos por Desktop figuran en raíces distintas. Revise el resultado de cada programa. Si falta un entorno, obtenga la versión estable 10.0 correspondiente de una fuente de confianza de Microsoft, para la arquitectura de la distribución. Si las raíces no coinciden, use una instalación de .NET que incluya ambos entornos bajo una misma raíz. Obtenga un inventario nuevo de un solo host después de corregirlo.
- **Código 2:** no se pudo interpretar el inventario o el uso del comando no es válido. Envíe solo la salida estándar de `dotnet --list-runtimes` de una ejecución correcta, en UTF-8 y de hasta 65 536 bytes. Si la lista está vacía, confirme que eligió el host correcto y compruebe si necesita instalar los entornos.

El comprobador solo analiza el texto de la lista; compara la escritura de las raíces sin resolver rutas ni alias y no muestra las rutas. No comprueba el equipo, no instala ni abre nada, no verifica la arquitectura o procedencia de los archivos y no garantiza que los programas puedan iniciarse.

## Instalar

Desde la raíz del repositorio, en PowerShell, asigne a las cuatro variables las rutas y la revisión verificadas. Ejecute:

```powershell
python -I -S -B tools/install_portable.py --archive $zip --manifest $manifiesto --revision $revision --destination $destino
```

Para exigir que el inventario enumere ambos requisitos antes de instalar, mantenga también la copia de confianza de `check_portable_runtimes.py` junto al instalador y añada `--require-runtime-inventory`. Use el mismo host de confianza que corresponda a la arquitectura de la distribución; obtenga su lista y compruebe el código de salida antes de enviarla al instalador.

```powershell
$inventario = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0) { throw 'No se pudo obtener el inventario de .NET.' }

$codificacionAnterior = $OutputEncoding
try {
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $inventario | python -I -S -B tools/install_portable.py --require-runtime-inventory `
        --archive $zip --manifest $manifiesto --revision $revision --destination $destino
    $resultado = $LASTEXITCODE
} finally {
    $OutputEncoding = $codificacionAnterior
}
```

Con esta opción, si la lista no contiene ambos requisitos en la misma raíz compartida, falta, no es válida o no se puede leer como entrada estándar no interactiva en UTF-8, el instalador se detiene antes de preparar los archivos y muestra `REJECTED` con el motivo. La lista no sustituye ninguna verificación del ZIP, del manifiesto ni del destino, y no demuestra que los entornos estén disponibles ni que los programas puedan abrirse.

El destino debe ser una carpeta que aún no exista, incluso si hay una carpeta vacía disponible. Los nombres formados por `di` y seis dígitos hexadecimales están reservados para la preparación temporal.

- **`INSTALLED` y código 0:** la herramienta verificó los 17 archivos de la distribución y el manifiesto antes de publicar la carpeta. Los ejecutables son `Desktop\DevAICleaner.Desktop.exe` y `Mcp\DevAICleaner.Mcp.exe`. No se registró ningún cliente MCP ni se otorgaron permisos de limpieza.
- **Código distinto de 0 antes de publicar la carpeta:** revise el diagnóstico. Si se indica una carpeta temporal, inspecciónela por separado. No la use como instalación terminada ni elimine carpetas solo por coincidir con el patrón de nombres.

### Verificar al terminar la instalación

Para comprobar la copia en su ubicación final, añada `--verify-installed`. Mantenga juntos los archivos de confianza `install_portable.py`, `verify_distribution.py`, [verify_installation.py](../tools/verify_installation.py) y [uninstall_portable.py](../tools/uninstall_portable.py), fuera de la instalación. Use las rutas exactas descritas en la sección siguiente para el destino y el manifiesto externo. Mantenga las herramientas, la carpeta superior, la copia y las demás entradas privadas, estables y bajo su control exclusivo durante toda la operación. No inicie Desktop ni MCP mientras se verifica la copia.

```powershell
python -I -S -B tools/install_portable.py --verify-installed --archive $zip --manifest $manifiesto --revision $revision --destination $destino
```

También puede añadir `--verify-installed` al ejemplo anterior con `--require-runtime-inventory`; en ese caso, mantenga además `check_portable_runtimes.py` junto a los otros archivos.

- **`INSTALLED_COPY_VERIFIED` y código 0:** la comprobación de solo lectura confirmó los archivos y la estructura de la carpeta publicada con el mismo manifiesto externo y la misma revisión. No demuestra que los programas puedan arrancar ni acredita la arquitectura o la procedencia.
- **`REJECTED` antes de publicar:** revise el motivo en la salida de error. Si falta algún archivo de herramienta necesario para verificar la copia, no se inicia la instalación.
- **`INSTALLED_BUT_UNVERIFIED` y código 1:** la carpeta se publicó, pero la comprobación falló o se interrumpió. La salida de error indica el destino y el motivo. El instalador deja la copia en su lugar sin reintentar, quitar ni sustituir archivos. **No ejecute Desktop ni MCP.** Inspeccione la copia con el comando independiente de la sección siguiente, con el mismo destino, manifiesto externo y revisión.

No vuelva a ejecutar el instalador sobre ese destino. Si solo se interrumpió la comprobación y la copia quedó intacta, el verificador independiente puede confirmar que coincide con el inventario; la vista previa de desinstalación puede entonces enumerar los objetivos sin quitar nada. Si cambiaron los bytes, ambos comandos rechazan la copia y la dejan en su lugar. Revise el diagnóstico sin ejecutar los programas. La vista previa no repara la copia ni permite forzar su eliminación.

## Verificar una copia ya instalada

Cierre Desktop y MCP. Mantenga la instalación, su carpeta superior y las entradas de la verificación privadas, estables y bajo su control exclusivo. Desde la raíz de un repositorio de confianza, fuera de la instalación, mantenga juntos [verify_installation.py](../tools/verify_installation.py), `uninstall_portable.py`, `install_portable.py` y `verify_distribution.py`. El verificador comparte las comprobaciones de solo lectura y no ofrece un modo de desinstalación.

Use un manifiesto de confianza obtenido por separado y guardado **fuera** de la instalación. No use `build.manifest` de la propia copia como referencia. Escriba rutas absolutas locales en NTFS fijo, con la letra de unidad en mayúscula, barras invertidas y los nombres largos exactos, respetando mayúsculas y minúsculas. Use la revisión esperada de 40 caracteres hexadecimales en minúsculas y una carpeta de instalación situada debajo de una carpeta superior privada.

```powershell
python -I -S -B tools/verify_installation.py --install-root $destino --manifest $manifiesto --revision $revision
```

- **`INSTALLED_COPY_VERIFIED` y código 0:** los 17 archivos, `build.manifest` y la estructura de `Desktop` y `Mcp` coinciden con el inventario externo, sin elementos adicionales.
- **Código distinto de 0:** no se verificó la copia; revise el diagnóstico en la salida de error. `--help` muestra el uso sin verificar nada y tampoco devuelve código 0.

Si la verificación o la vista previa de desinstalación muestra `[WinError 2]`, no se encontró el archivo indicado. Revise la ruta y la integridad de la copia sin ejecutar sus programas.

No comprueba el ZIP ni lee la entrada estándar. No inicia los programas, no modifica ni quita archivos y no registra clientes. La coincidencia no demuestra que los programas puedan arrancar ni acredita la arquitectura o la procedencia. Si sospecha que la copia está comprometida, no la ejecute; restáurela a partir de una fuente de confianza independiente.

## Desinstalar una copia verificada

Cierre Desktop y MCP antes de comenzar. Use esta herramienta solo si la instalación y su carpeta superior son privadas, permanecen estables y están bajo su control exclusivo. Ejecute el comando desde fuera de la instalación y mantenga [uninstall_portable.py](../tools/uninstall_portable.py), `install_portable.py` y `verify_distribution.py` juntos en una ubicación de confianza, fuera de la carpeta que va a quitar.

Use el manifiesto de confianza obtenido por separado, **fuera** de la carpeta de instalación, y la revisión esperada de 40 caracteres en minúsculas. No use `build.manifest` de la propia instalación como prueba. Para ambas rutas, escriba la letra de unidad en mayúscula, barras invertidas y los nombres largos exactos, con sus mayúsculas y minúsculas. Solo se admiten rutas absolutas locales en NTFS fijo, sin enlaces ni redirecciones. La instalación debe estar debajo de una carpeta superior privada, no directamente en la raíz de la unidad.

```powershell
python -I -S -B tools/uninstall_portable.py --install-root $destino --manifest $manifiesto --revision $revision
```

Sin `--confirm`, el comando solo verifica y muestra la ruta, la revisión y todos los objetivos. No quita ni ejecuta archivos. Revise la lista: se limita a los 17 archivos esperados, `build.manifest` y las tres carpetas de la instalación (`Desktop`, `Mcp` y la propia carpeta de instalación). Si falta algo, sobran miembros, cambiaron los bytes o no se pueden verificar los objetos exactos, el comando se niega a continuar. No admite enlaces múltiples ni flujos de datos adicionales.

Si quiere **eliminarlos permanentemente, sin pasar por la Papelera**, repita el comando con `--confirm` en una consola interactiva de Windows. Vuelva a revisar la lista y escriba personalmente la ruta y la revisión exactas cuando se le soliciten. Una respuesta distinta o incompleta cancela la operación. No canalice ni automatice las respuestas ni delegue la confirmación. La herramienta vuelve a verificar la selección antes de quitar nada; esto no le permite usar ni modificar la instalación mientras se realiza la operación.

- **`UNINSTALLED` y código 0 con `--confirm`:** se quitaron los objetos indicados. Se conservan la carpeta superior, el manifiesto externo y los demás archivos. No se modifican el registro, la configuración, los permisos ni las vinculaciones con clientes MCP.
- **Código 1:** no se intentó quitar ningún objeto. Revise el motivo de la negativa.
- **Código 2:** se detuvo la operación. Revise qué rutas se quitaron, cuáles tienen un resultado incierto y cuáles no se intentaron quitar. No se deshacen los cambios ni se reintenta automáticamente.
