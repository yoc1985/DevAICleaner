# DevAICleaner — Plan de implementación para Windows 11

**Estado:** plan y charter aprobados; el propietario autorizó continuar con las unidades restantes del plan. **Primer hito:** el propietario confirmó que la aplicación WPF abre desde Visual Studio (U1). **Primer entregable interactivo:** escanear y simular sin borrar (U1–U3). **Objetivo de la primera versión:** limpieza reversible elegida por el usuario y asistencia de un agente local mediante MCP, sin concederle permisos de borrado.

## Especificación del propietario (literal)

> si, prefiero ir con pasos seguros para no permitir borrar nada importante por error, hay que agregar los guarda railes pero la idea es darle la posibilidad real al usuario que pueda elegir que borrar.
> - otra cosa que no está en el plan es que necesito agregarle que permita ser utilizada por un agente de ia local a través de un mcp, disena eso.
> - haz los cambios que me recomiendas y deja el plan definitivo. esos 4 documento eran de referencia inical y tu puedes modificarlos y utilizarlos como creas mejor.
> - al terminar si primero tengo que crear yo el proyecto dime como lo hago paso a paso.
> - ya quité el modo plan y te puse el modo ingenium para trabajar con lo que dicta esa skill

**Aprobación de implementación (literal, 2026-12-02):**

> Apruebo el plan y el charter de DevAICleaner y autorizo comenzar únicamente la U1 — Arranque WPF. Registrá esta aprobación textualmente en `docs/PLAN.md`.

**Confirmación de U1 y autorización para continuar (literal, 2026-12-02):**

> ya lo ejecuté con vs y salió la app. continua el trabajo sin mi intervencion porque no estaré en la pc. sigue mientras quede que hacer en el plan. puedes ejecutar tu la app y revisarla. tienes permiso para lo que necesites

**Integración local de bloques terminados (literal, 2026-12-03 UTC):**

> al terminar los bloques haz commit y merge a main para poder revisarlo desde la solicion

Los bloques aprobados por sus verificaciones se integran en `main` local. No se publica ni se abre un PR.

**Preparación de ejecución:** el propietario autorizó un commit base local si `master` seguía sin commits, limitado al plan, el [charter](../ingenium/charter.md) y los archivos de referencia.

## Experiencia y alcance

1. El usuario elige un modo (`IA y desarrollo` o `Limpieza general`) y autoriza carpetas locales concretas. Escanear no modifica los objetivos. Se muestran resultados parciales, omisiones, progreso y cancelación sin congelar la interfaz.
2. La tabla muestra objetivo, ruta completa, regla y motivo, categoría, tamaño estimado, fecha de última modificación, riesgo y si el elemento es reciclable. Tiene búsqueda, filtros por categoría, riesgo y antigüedad, orden numérico por bytes y acciones para copiar/abrir la ruta. La fecha es una señal de antigüedad, no de uso real. Los tamaños lógicos son estimaciones, no una promesa de espacio libre (por ejemplo, con enlaces duros o compresión).
3. Nada se marca al iniciar ni se restaura como selección confirmada al reescanear. El usuario puede elegir o excluir elementos individualmente, proteger rutas y seleccionar en bloque **solo elegibles de bajo riesgo dentro del filtro visible**. Medios requieren selección individual y aviso; altos y no verificados no se pueden limpiar en esta versión. Los cambios de filtro no ocultan selecciones de la confirmación: esta muestra el conjunto completo, las rutas, los conteos y las exclusiones.
4. El modo simulación usa la misma validación previa y nunca llama a APIs de borrado. Fuera de simulación, **Mover a Papelera** requiere confirmación del lote en WPF. Se distinguen movidos, omitidos, fallidos y no procesados por cancelación. Mover a Papelera no libera necesariamente espacio en ese momento; no se ofrece vaciarla en esta versión.
5. En la primera versión, los únicos tipos candidatos a reciclaje son **archivos individuales** de artefactos `.NET obj` y archivos temporales de usuario que satisfagan todas las verificaciones. No se reciclan directorios `obj` completos. Si U4 no puede demostrar el reciclaje seguro para un tipo, permanece en modo inspección. `node_modules`, salidas web/Android/Python y cachés de agentes aún no validadas no se habilitan por coincidencia de nombre; se incorporan por regla con evidencia y pruebas. No se toca Windows Update, archivos de sistema, runtimes, modelos locales, `storage`, `workspaceStorage`, sesiones, credenciales ni configuraciones. Borrado permanente, elevación, discos completos, otras cuentas, rutas de red y vaciado de Papelera quedan fuera; requieren aprobación separada para incorporarse.

## Guardas obligatorias

| Situación | Comportamiento |
|---|---|
| Raíces y límites | Solo rutas absolutas locales de volúmenes fijos compatibles; selección de carpetas por el usuario, no de discos enteros. Resolver las carpetas especiales con Windows. Validar identidad, volumen y contención real por componentes; no aceptar rutas ambiguas ni confiar en prefijos de texto. Proteger raíces de escaneo y de volumen, perfiles, archivos de la propia app, carpetas de sistema e instalación; el catálogo solo puede agregar restricciones. |
| Git y código | No reciclar raíces de repos, metadatos Git (`.git` directorio o archivo), repos anidados, archivos versionados ni código o datos no clasificados. Se puede explorar dentro del repo; para reciclar `obj`, comprobar el contexto y que sus contenidos sean regenerables. Una regla basada en un nombre o en `.gitignore` no basta. Si el estado Git o el árbol no se puede inspeccionar, no reciclar el candidato. |
| Contexto de reglas | Distinguir nombre de carpeta, patrón de archivo y ruta base. Los tipos, el alcance, los marcadores y su profundidad se declaran de forma explícita. Cada regla activada debe tener evidencia de que los datos se regeneran. La regla de `obj` requiere un proyecto `.NET` contiguo, artefactos reconocidos y ningún contenido sin clasificar. Las reglas futuras de `node_modules` deben detectar workspaces/monorepos: si son compartidos o ambiguos, no permitir selección masiva ni reciclaje sin política específica validada. |
| Temporales | Resolver únicamente `LocalApplicationData/Temp`, no una ruta arbitraria tomada de `%TEMP%`. Considerar solo archivos individuales con `LastWriteTimeUtc` de más de 24 horas; volver a validar la edad antes de reciclar. Nunca mover la raíz ni aprobar una carpeta entera por su fecha. Excluir sesiones activas, rutas protegidas, elementos bloqueados y casos de identidad incierta. |
| Enlaces y cambios | No seguir puntos de reanálisis (`ReparsePoint`), enlaces simbólicos, junctions o puntos de montaje, incluidos ancestros y contenido de candidatos. El plan de limpieza es una instantánea inmutable con identificadores de volumen/objeto y estado observado. Revalidar al confirmar y al ejecutar; si algo cambió o no se pudo comprobar, omitirlo y pedir reescaneo. No pasar un árbol a una eliminación recursiva opaca. Procesar solamente entradas verificadas y omitirlas si el adaptador no puede mantener las garantías hasta su entrega al sistema. |
| Papelera | U4 debe demostrar, por tipo y volumen, que el shell recibe el objeto verificado y que no puede degradar a borrado permanente. Una secuencia «verificar la ruta y después borrarla por nombre» no prueba identidad. Si el adaptador no puede preservar esas garantías, no se habilita la acción. No aceptar confirmaciones del shell que cambien el tipo de operación. Rutas largas, límites del shell, volúmenes incompatibles o fallos ⇒ omitir o informar fallo. `longPathAware` no implica compatibilidad con la Papelera. |
| Catálogo y concurrencia | Catálogo de fábrica validado por versión y esquema estricto. Configuración de usuario separada; solo permite restringir o deshabilitar. Catálogo/configuración inválidos ⇒ sin limpieza. Deduplicar identidades y relaciones padre/hijo; rechazar solapamientos en el plan ejecutable. Ejecutar un lote a la vez; cancelar entre operaciones, sin prometer revertir las que ya confirmó Windows. |

## MCP local: el agente propone, la aplicación decide

**Transporte y aislamiento.** El cliente de IA inicia `DevAICleaner.Mcp.exe` como subproceso MCP por `stdio`, con el SDK oficial de C#. `stdout` se reserva para el protocolo; diagnóstico mínimo en `stderr`. No hay HTTP, escucha de red, elevación ni herramientas genéricas de shell o acceso a archivos. El ejecutable MCP no referencia ni instancia el ejecutor de limpieza. La app WPF debe estar abierta y el usuario debe habilitar el acceso en ella.

**Permiso y enlace local.** WPF administra raíces compartidas y revocables, separadas de las del escaneo manual. IPC local por named pipe con `CurrentUserOnly` en ambos extremos, rechazo de clientes remotos y verificación del nivel de elevación. Flujo soportado: el usuario abre **Acceso de agente** en WPF, elige raíces y habilita una ventana de emparejamiento de 2 minutos; el cliente MCP inicia el ejecutable configurado, que solicita acceso; WPF muestra el ejecutable y PID identificados por Windows y el usuario acepta o rechaza esa conexión. Después de aceptar, WPF completa un desafío aleatorio de un solo uso, vinculado a ese canal y manejado solo en memoria; no pasa por argumentos, logs ni respuestas MCP. No hay acceso antes de la aceptación. Cerrar la app, desconectar o revocar invalida sesiones, trabajos y propuestas pendientes. Esto limita conexiones accidentales y otros usuarios; no es una frontera contra software malicioso con control de la misma cuenta.

| Herramienta | Entradas y resultado |
|---|---|
| `cleaner_list_roots` | Devuelve solo IDs y etiquetas de las raíces que el usuario compartió para esa conexión. |
| `cleaner_start_scan` | Recibe IDs de raíz y modo permitidos; inicia una tarea de solo lectura y devuelve `scanId`. No acepta rutas ni patrones del cliente. |
| `cleaner_scan_status` | Devuelve estado, progreso y conteos de un `scanId` propio. |
| `cleaner_list_candidates` | Recibe `scanId` y cursor; devuelve página de IDs opacos, tamaño estimado, riesgo, regla, motivo y posibilidad de reciclar. No devuelve rutas absolutas, contenido de archivos ni logs; la ruta real está disponible solo en WPF. |
| `cleaner_cancel_scan` | Solicita cancelación de un escaneo propio; no ejecuta ni modifica archivos. |
| `cleaner_prepare_cleanup` | Recibe `scanId` e IDs de candidatos. Crea una propuesta temporal para revisar en WPF; devuelve ID, conteos y vencimiento. No marca la selección final, no concede autorización y no mueve nada. |

**Flujo:** emparejar → escanear raíces compartidas → proponer por IDs → revisar en WPF → el usuario ajusta la selección → confirma en WPF o descarta. WPF comprueba y consume la propuesta mientras congela la selección exacta como lote local en una única transición. Si el vencimiento, la revocación, la desconexión o el cambio de catálogo/escaneo ocurre antes, no arranca. Después, solo WPF controla el lote y su cancelación; cada objeto se revalida igual que en una selección manual. Ningún mensaje MCP/IPC, argumento `confirm`, anotación MCP o instrucción del agente puede sustituir el gesto de confirmación local.

**Contrato v1.** DTOs versionados, resultados estructurados y errores sin rutas ni excepciones internas (`APP_UNAVAILABLE`, `ACCESS_DENIED`, `INVALID_ARGUMENT`, `STALE_SCAN`, `LIMIT_EXCEEDED`). Rechazar IDs ajenos o desconocidos, campos no permitidos y mensajes fuera de límite. Aplicar límites antes de almacenar, deserializar o encolar trabajo: 64 KiB por mensaje de entrada `stdio`/IPC, una conexión local autorizada, hasta 60 solicitudes por minuto y un escaneo activo por aplicación. El escaneo MCP se limita a 10 min, 100.000 entradas visitadas y 5.000 candidatos; se conserva un solo resultado MCP hasta 30 min o hasta el próximo escaneo, con páginas de hasta 100. Una propuesta pendiente, hasta 200 IDs y 10 min de validez. Los trabajos truncados se informan como parciales y no producen propuestas ejecutables. Tratar nombres y etiquetas como datos no confiables, nunca como instrucciones. Registrar accesos y resultados localmente, sin secretos ni contenido; la app no envía telemetría ni garantiza que el cliente/modelo no reenvíe metadatos fuera de la máquina.

## Stack y organización

- **Windows 11, C# 14, .NET 10 LTS y WPF/MVVM.** `DevAICleaner.slnx` en la raíz y WPF como proyecto de inicio. `Core` contiene contratos, reglas y modelos como `CleanItem`, `ScanRule`, `CleanMode` y `RiskLevel`; no depende de WPF, IPC ni APIs destructivas. `Windows` implementa detección y operaciones del sistema. `Desktop` compone la UI y es el único proceso autorizado por el diseño para ejecutar limpieza. `Mcp` consume únicamente el contrato IPC de lectura/propuesta.
- `docs/DevAICleaner.csproj`, `docs/app.manifest` y `docs/rules.json` son insumos de diseño, no la app. U1 traslada la configuración WPF y el manifiesto (`asInvoker`, `longPathAware`, `PerMonitorV2`). U2 incorpora el catálogo de fábrica como recurso versionado; las preferencias y protecciones adicionales se guardan bajo `%LOCALAPPDATA%/DevAICleaner`.
- `CommunityToolkit.Mvvm` para comandos asíncronos y estado observable. Tema WPF clásico de base; Fluent es opcional, con vuelta al tema clásico, prueba de alto contraste y sin suprimir `WPF0001` globalmente. Escaneo incremental, hilos de E/S acotados, cancelación, `System.IO.EnumerationOptions` y `DataGrid` virtualizada. Auditoría local con rotación: fecha, regla, ruta, tamaño estimado y resultado, sin contenido ni credenciales.

## Unidades de implementación

Un único dueño por mapa. Tras U1, el orquestador es dueño de los cambios compartidos en la solución, referencias de proyecto y puntos de composición; se aplican en integración, no en ramas paralelas. Las pruebas aisladas son previas al merge; el humo de composición y las pruebas de extremo a extremo se ejecutan en el candidato integrado antes de incorporarlo a la rama principal.

| Unidad | Depende de | Mapa exclusivo | Criterio de aceptación |
|---|---|---|---|
| U1 — Arranque WPF | — | `DevAICleaner.slnx`, `global.json`, `.gitignore`, `src/DevAICleaner.Desktop/` (excepto subárboles de U3 y U6) | Construye y arranca con F5 como usuario normal, sin limpiar al inicio. Registrar y fijar un SDK soportado que pase CLI y F5 con el destino .NET 10. |
| U2 — Política y escaneo | U1 | `src/DevAICleaner.Core/`, `src/DevAICleaner.Windows/Scanning/`, proyecto `DevAICleaner.Windows.csproj`, `tests/DevAICleaner.Scan.Tests/` | Catálogo estricto, protecciones, contexto, estimaciones, exclusiones y cancelación comprobados con datos sintéticos. |
| U3 — Inspección y simulación | U2 | `src/DevAICleaner.Desktop/Workflow/`, `tests/DevAICleaner.Desktop.Tests/` | Selección individual, filtros, protector de rutas, vista previa y simulación sin efectos; selección obsoleta invalidada. |
| U4 — Papelera verificada | U3 | `src/DevAICleaner.Windows/Recycle/`, `tests/DevAICleaner.Recycle.Tests/` | Prueba aislada del adaptador con archivos de prueba, sin borrado permanente; en integración, confirmación WPF y auditoría parcial. U3 reserva el contrato de activación en Desktop. |
| U5 — Adaptador MCP | U2 | `src/DevAICleaner.Mcp/`, `src/DevAICleaner.Mcp.Contracts/`, `tests/DevAICleaner.Mcp.Tests/` | Protocolo `stdio` real, herramientas registradas explícitamente, contratos versionados, sin dependencia destructiva. Pruebas contra un IPC falso y un cliente MCP local. |
| U6 — Enlace MCP–WPF | U4 y U5 | `src/DevAICleaner.Desktop/AgentAccess/`, `tests/DevAICleaner.AgentAccess.Tests/` | Pruebas aisladas de emparejamiento, revocación, límites y confirmación; en integración, prueba `stdio`–WPF y garantía de que MCP/IPC no puede autorizar reciclaje. |

La cobertura posterior de agentes (OpenCode, Pi/OMP, Codex, Hermes, DeepSeek Harness, Antigravity, Kilo, mcode, Cursor, Windsurf y Claude) y de cachés de SDK/navegadores se solicita por herramienta y versión. No ampliar la elegibilidad con un comodín ni dar por validadas rutas históricas.

## Verificación y aprobación

- **Puerta base:** restaurar, compilar y ejecutar pruebas de la solución en Windows por separado; después, F5 y comprobación manual de selección, filtros y teclado. Para U2/U4/U6, verificador fresco distinto del escritor antes de integrar.
- **Pruebas negativas obligatorias:** temporal reciente junto a uno viejo, `obj` con código versionado o no clasificado, worktree con `.git` como archivo, raíz o descendiente protegido, caracteres/variantes de ruta, junction en un ancestro, cambio de identidad entre escaneo y ejecución, acceso denegado, solapamientos, fallo de Papelera, cancelación y resultados parciales. Probar restauración de un señuelo descartable desde la Papelera; no tocar proyectos, perfiles ni cachés reales.
- **Pruebas MCP:** `initialize`, `tools/list` y `tools/call` con un cliente local, formato `stdout`, segundo cliente sin permiso, raíces no compartidas, propuestas vencidas/repetidas/revocadas, revocación simultánea a la confirmación, WPF cerrado, límites de entrada y trabajo, y verificación de que ninguna llamada provoca reciclaje. Antes de publicar, probar con al menos un cliente local real sin habilitar shell dentro de esta integración.
- **Alternativas descartadas:** exclusión de repos completos (inutiliza el escaneo de desarrollo); borrado recursivo por nombre o por fallo de reciclaje (no preserva la selección); MCP con `delete/execute`, HTTP local o aprobación delegada en el cliente (amplía la superficie sin aportar a la autorización humana); habilitar el catálogo amplio anterior por defecto (las rutas no están verificadas).

## Arranque en Visual Studio

**No es necesario crear el proyecto a mano.** La solución y el proyecto WPF de U1 están en este repositorio. `global.json` selecciona el SDK estable 11.0.100 y permite parches de esa misma banda. El proyecto conserva el destino `net10.0-windows` y C# 14.

1. Abrir Visual Studio 2026 sin ejecutar como administrador → **Abrir un proyecto o una solución** → `F:\WORK\PERSONAL\DevAICleaner\DevAICleaner.slnx`.
2. Si Visual Studio pide componentes, usar **Visual Studio Installer → Modificar → Desarrollo de escritorio con .NET**. No crear un proyecto .NET Framework ni abrir el `.csproj` de `docs` como app.
3. En el Explorador de soluciones, si no quedó seleccionado, clic derecho en `DevAICleaner.Desktop` → **Establecer como proyecto de inicio**. Seleccionar `Debug` y presionar **F5**.
4. U1 se considera aceptada si abre la ventana sin elevación y sin modificar objetivos. La inspección, el reciclaje y MCP se incorporan por separado.

**Evidencia de U1 (2026-12-02):** pasaron la restauración y la compilación por CLI (0 advertencias, 0 errores) y la compilación con Visual Studio 2026 Community 18.12.0 (`devenv.com ... /Build Debug`). Al ejecutar directamente el binario, se observó la ventana `DevAICleaner`, el proceso no estaba elevado y cerró con código 0. La verificación independiente confirmó el manifiesto incrustado y el alcance del arranque. No había proyectos de prueba en U1. El propietario confirmó que la aplicación abrió al ejecutarla desde Visual Studio; el orquestador no reprodujo el arranque interactivo con F5.

**Fuentes:** [compatibilidad SDK/Visual Studio](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs), [WPF y MSBuild](https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props-desktop), [MVVM Toolkit](https://learn.microsoft.com/en-us/dotnet/communitytoolkit/mvvm/), [rutas largas de Windows](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation), [SDK MCP de C#](https://github.com/modelcontextprotocol/csharp-sdk), [especificación MCP](https://modelcontextprotocol.io/specification/), [opciones de named pipe en .NET](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions?view=net-10.0). Cada unidad vuelve a comprobar las versiones y APIs efectivas antes de escribir código.
