| Escenario | Msg TX | Bytes WAN | Latencia [ms] | Recuperados [%] |
|---|---|---|---|---|
| Cloud | 81 | 29394 | 121.5 | — |
| Edge | 12 | 5110 | 19.0 | — |
| Offline | 9 | 6060 | 4539.4 | 100.0 |
| Twin command | 10 | — | 39.8 | 100.0 |

### A. Crudo vs agregado (trafico WAN)

| Métrica | Valor |
|---|---|
| Duracion por modo [s] | 30 |
| Mensajes WAN crudo | 81 |
| Mensajes WAN agregado | 12 |
| Bytes WAN crudo (B_raw) | 29394 |
| Bytes WAN agregado (B_edge) | 5110 |
| R_trafico = 1 - B_edge/B_raw | 0.8 |

### B. Regla en Cloud vs en Edge (latencia de respuesta)

| Métrica | Valor |
|---|---|
| Edge (WAN 50 ms) mediana [ms] | 19.0 |
| Edge (WAN 50 ms) media [ms] | 18.6 |
| Edge (WAN 50 ms) p95 [ms] | 20.9 |
| Edge (WAN 50 ms) max [ms] | 20.9 |
| Cloud (WAN 50 ms) mediana [ms] | 121.5 |
| Cloud (WAN 50 ms) media [ms] | 120.3 |
| Cloud (WAN 50 ms) p95 [ms] | 130.1 |
| Cloud (WAN 50 ms) max [ms] | 130.1 |
| Edge (WAN 150 ms) mediana [ms] | 7.0 |
| Edge (WAN 150 ms) media [ms] | 6.9 |
| Edge (WAN 150 ms) p95 [ms] | 7.1 |
| Edge (WAN 150 ms) max [ms] | 7.1 |
| Cloud (WAN 150 ms) mediana [ms] | 317.1 |
| Cloud (WAN 150 ms) media [ms] | 316.9 |
| Cloud (WAN 150 ms) p95 [ms] | 319.6 |
| Cloud (WAN 150 ms) max [ms] | 319.6 |
| Repeticiones por configuracion | 5 |

### C. Desconexion del backend (store-and-forward)

| Métrica | Valor |
|---|---|
| Caida del backend [s] | 30 |
| Eventos generados durante la caida | 9 |
| Eventos generados en total | 17 |
| Backlog maximo | 9 |
| Tiempo de vaciado desde que vuelve la API [s] | 4.5 |
| Bytes reenviados en la recuperacion | 6060 |
| Eventos nuevos en BD | 17 |
| Recuperados [%] | 100.0 |
| event_id repetidos en eventos | 0 |
| event_id repetidos en lecturas | 0 |

### D. Convergencia del Digital Twin

| Métrica | Valor |
|---|---|
| Cambios de desired | 10 |
| Convergidos | 10 |
| T_conv media [ms] | 39.8 |
| T_conv desv. [ms] | 17.4 |
| T_conv p50 [ms] | 47.5 |
| T_conv p95 [ms] | 51.1 |
| T_conv max [ms] | 51.1 |
| Twin OFFLINE con el nodo caido | True |
| T_conv con nodo caido 5 s [ms] | 5215.4 |
| Convergencia tras reconectar [ms] | 285.1 |
| Sync final | SYNCED |
| Reinicios del nodo con twin SYNCED | 3 |
| Reinicios recuperados | 3 |
| Arranque -> desired reaplicado p50 [ms] | 67.9 |
| Arranque -> desired reaplicado max [ms] | 68.3 |

### E. Idempotencia (sin duplicados)

| Métrica | Valor |
|---|---|
| Duplicados emitidos por los nodos | 13 |
| Duplicados filtrados por el Edge | 13 |
| Re-POST: aceptados 1.er envio | 20 |
| Re-POST: aceptados 2.o envio | 0 |
| Re-POST: duplicados 2.o envio | 20 |
| eventos: total | 6287 |
| eventos: distintos | 6287 |
| lecturas: total (con event_id) | 5210 |
| lecturas: distintos | 5210 |
| count == count distinct | True |

### F. Caida del broker (buffer en el nodo, QoS 0)

| Métrica | Valor |
|---|---|
| Caida del broker [s] | 20 |
| Lecturas generadas por el nodo | 45 |
| Guardadas en la RAM del nodo | 20 |
| Lecturas distintas en BD | 45 |
| Recuperadas [%] | 100.0 |
| Duplicadas en BD | 0 |
| Reconexion del nodo [s] | 0.4 |
| Hueco maximo entre fechas [s] (periodo 1 s) | 3.5 |

### Conclusiones

- A: agregar en el Edge (una media por ventana de lecturas) redujo el trafico WAN de 29394 B a 5110 B: R_trafico = 82.6%.
- B: con WAN de 50 ms la regla en el Edge responde en 19.0 ms (mediana) frente a 121.5 ms en la nube (6x); la del Edge no depende de la WAN.
- B: con WAN de 150 ms la regla en el Edge responde en 7.0 ms (mediana) frente a 317.1 ms en la nube (45x); la del Edge no depende de la WAN.
- C: con el backend caido 30 s el buffer llego a 9 eventos y se vacio en 4.5 s tras volver la API (incluye la espera del backoff); recuperados 100.0 %, 0 duplicados en BD.
- D: T_conv medio 39.76 ms (p95 51.1 ms) en 10/10 cambios; con el nodo caido el twin quedo OFFLINE y convergio 285.1 ms despues de reconectar. Tras reiniciar el nodo, 3/3 veces recupero su desired (p50 67.88 ms).
- E: el Edge filtro 13 de 13 duplicados; el re-POST del mismo lote dio 0 aceptados y 20 duplicados; count == count distinct: True.
- F: con el broker caido 20 s el nodo guardo 20 lecturas en RAM; llegaron a la BD 45 de 45 (100.0 %), 0 duplicadas (hueco maximo entre fechas 3.47 s).
