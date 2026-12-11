# L53 · Bytecode auténtico y copia manual en el escáner

Prueba de inspección local sobre el árbol de producto de `eb14755`. A diferencia de los archivos opacos de L51, CPython 3.14.3 aislado compiló una fuente sintética con invalidación por hash comprobado y optimización cero, sin importarla. Se colocó una copia idéntica en otra carpeta seleccionada y una tercera fuera del alcance.

| Superficie | Resultado |
| --- | --- |
| Escáner de fábrica | 0 hallazgos; recorrido completo, sin omisiones. |
| Regla personalizada de nombre exacto | 2 observaciones: resultado auténtico y copia manual. Ninguna fuera de la selección. |
| Revalidación | Ambas clasificadas como `InspectionOnly`; `CustomRuleInspection`, sin disponibilidad de Papelera. |
| Simulación, Papelera, permanente, MCP | No se invocaron. No se inició la aplicación de escritorio. |

El inventario de cuatro archivos y sus directorios coincidió antes y después en rutas, longitudes y hashes. Los tres archivos de bytecode de 254 bytes tenían SHA-256 `071C53ED55EFE4B83371AA145BBBB073D21ED06B61DDB570229B7E5F68FE3927`. Ni el nombre ni esos bytes distinguen la copia manual del archivo producido en su ubicación original.

Evidencia local: `D:/AgentWork/Temp/DevAICleaner/relay-pyc-observe-0qcrmnmf/` contiene el programa, el fixture y los registros. SHA-256 de `probe.log`: `4CB6CFC3D05077704C606AE608A52630F6B562584ACCD3FA6757AA2D2EB3796C`.
