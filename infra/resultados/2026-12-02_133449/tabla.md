| Escenario | Msg TX | Bytes WAN | Latencia [ms] | Recuperados [%] |
|---|---|---|---|---|
| Cloud | 66 | 24072 | 127.5 | — |
| Edge | 13 | 4944 | 15.6 | — |
| Offline | 9 | 5313 | 4273.7 | 100.0 |
| Twin command | 10 | — | 45.2 | 100.0 |

### A. Crudo vs agregado (trafico WAN)

| Métrica | Valor |
|---|---|
| Duracion por modo [s] | 30 |
| Mensajes WAN crudo | 66 |
| Mensajes WAN agregado | 13 |
| Bytes WAN crudo (B_raw) | 24072 |
| Bytes WAN agregado (B_edge) | 4944 |
| R_trafico = 1 - B_edge/B_raw | 0.8 |

### B. Regla en Cloud vs en Edge (latencia de respuesta)

| Métrica | Valor |
|---|---|
| Edge (WAN 50 ms) media [ms] | 15.6 |
| Edge (WAN 50 ms) p95 [ms] | 18.8 |
| Cloud (WAN 50 ms) media [ms] | 127.5 |
| Cloud (WAN 50 ms) p95 [ms] | 137.1 |
| Edge (WAN 150 ms) media [ms] | 9.1 |
| Edge (WAN 150 ms) p95 [ms] | 10.1 |
| Cloud (WAN 150 ms) media [ms] | 323.1 |
| Cloud (WAN 150 ms) p95 [ms] | 324.6 |
| Repeticiones por configuracion | 5 |

### C. Desconexion del backend (store-and-forward)

| Métrica | Valor |
|---|---|
| Caida del backend [s] | 30 |
| Eventos generados durante la caida | 9 |
| Eventos generados en total | 15 |
| Backlog maximo | 9 |
| Tiempo de vaciado desde que vuelve la API [s] | 4.3 |
| Bytes reenviados en la recuperacion | 5313 |
| Eventos nuevos en BD | 15 |
| Recuperados [%] | 100.0 |
| event_id repetidos en eventos | 0 |
| event_id repetidos en lecturas | 0 |

### D. Convergencia del Digital Twin

| Métrica | Valor |
|---|---|
| Cambios de desired | 10 |
| Convergidos | 10 |
| T_conv media [ms] | 45.2 |
| T_conv desv. [ms] | 12.0 |
| T_conv p50 [ms] | 49.3 |
| T_conv p95 [ms] | 51.5 |
| T_conv max [ms] | 51.5 |
| Twin OFFLINE con el nodo caido | True |
| T_conv con nodo caido 5 s [ms] | 5219.5 |
| Convergencia tras reconectar [ms] | 236.8 |
| Sync final | SYNCED |

### E. Idempotencia (sin duplicados)

| Métrica | Valor |
|---|---|
| Duplicados emitidos por los nodos | 13 |
| Duplicados filtrados por el Edge | 13 |
| Re-POST: aceptados 1.er envio | 20 |
| Re-POST: aceptados 2.o envio | 0 |
| Re-POST: duplicados 2.o envio | 20 |
| eventos: total | 1202 |
| eventos: distintos | 1202 |
| lecturas: total (con event_id) | 894 |
| lecturas: distintos | 894 |
| count == count distinct | True |

### Conclusiones

- A: agregar en el Edge (ventana de 10 lecturas) redujo el trafico WAN de 24072 B a 4944 B: R_trafico = 79.5%.
- B: con WAN de 50 ms la regla en el Edge responde en 15.6 ms frente a 127.5 ms en la nube (8x); la del Edge no depende de la WAN.
- B: con WAN de 150 ms la regla en el Edge responde en 9.1 ms frente a 323.1 ms en la nube (35x); la del Edge no depende de la WAN.
- C: con el backend caido 30 s el buffer llego a 9 eventos y se vacio en 4.3 s tras volver la API (incluye la espera del backoff); recuperados 100.0 %, 0 duplicados en BD.
- D: T_conv medio 45.19 ms (p95 51.5 ms) en 10/10 cambios; con el nodo caido el twin quedo OFFLINE y convergio 236.8 ms despues de reconectar.
- E: el Edge filtro 13 de 13 duplicados; el re-POST del mismo lote dio 0 aceptados y 20 duplicados; count == count distinct: True.
