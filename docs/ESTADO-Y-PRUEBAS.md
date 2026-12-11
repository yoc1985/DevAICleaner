# Estado de entrega y pruebas de escritorio

Referencia de código: `259aede`. En esta revisión pasaron 1.102 pruebas .NET y 26 pruebas Python, sin errores ni omisiones. Las operaciones nativas de la suite se limitaron a archivos sintéticos. No es una certificación sobre los archivos personales de quien usa la aplicación.

## Inicio

En Windows 11, con Visual Studio 2026, la carga **Desarrollo de escritorio con .NET** y el SDK indicado en `global.json`, abra `DevAICleaner.slnx`, seleccione `DevAICleaner.Desktop` como proyecto de inicio y presione **F5** en Debug, sin elevar privilegios. Empiece por inspeccionar una copia de un proyecto conocido. Revise las rutas completas; una marca selecciona un elemento para revisión, no autoriza su eliminación.

## Alcance actual

| Objetivo | Qué permite |
| --- | --- |
| Archivos temporales elegibles | Inspección y simulación; acciones manuales separadas de Papelera y eliminación permanente para archivos que satisfagan la regla y las protecciones. No se admite cualquier archivo por tener extensión `.tmp`. |
| Proyectos .NET | Inspección de carpetas reconocidas. Papelera para **una carpeta marcada elegible** por operación. La revisión de eliminación permanente es independiente. Un `bin` compatible o un `obj` de restauración debe superar la validación del árbol, la identidad y las protecciones de Git. No se admite cualquier carpeta llamada `bin` u `obj`. |
| npm | Inspección de `node_modules` reconocido en las raíces elegidas. No hay acción de limpieza. Una selección mixta no autoriza ejecutar solo el subconjunto .NET. |
| Otras familias y almacenamiento de IA | Las coincidencias de reglas y filtros de antigüedad sirven para inspeccionar. Por sí solas no prueban procedencia ni autorizan eliminar. |
| Cliente MCP | Emparejamiento, inspección y propuesta para revisión según los permisos concedidos. Los contratos y recibos experimentales no habilitan borrado desde el cliente. |

En una prueba independiente de la aplicación Windows en `ae6cde5`, una carpeta sintética `obj` volvió de la Papelera a su ruta original con la misma identidad. En otro proyecto, un archivo bloqueado hizo que la aplicación rechazara la operación antes de entregarla a Windows; las 32 entradas quedaron intactas. Son dos casos concretos, no una prueba de todas las familias. La aplicación no debe sustituir la Papelera por borrado permanente. Un archivo incorporado después de la última validación podría viajar con la carpeta que Windows mueve.

## Qué falta para completar el alcance previsto

- Calificar cada familia y acción restante con pruebas de procedencia, regeneración y rechazo; por ejemplo, npm, variantes de `obj` posteriores a compilación, herramientas web, Python, Android y almacenamiento de herramientas de IA. La capacidad de observación no implica capacidad de borrado.
- Completar la aceptación de escritorio de extremo a extremo: selección y desmarcado, cancelación, foco de teclado, alto contraste, tamaño mínimo y resultados por objetivo. Validar por separado Papelera, restauración y eliminación permanente con proyectos desechables distintos.
- Completar el recorrido de un cliente MCP real: consentimiento visible del usuario, vínculo con el objetivo y la acción exactos, revocación y caducidad; después, verificar las operaciones y sus rechazos sin depender de un cliente simulado.
