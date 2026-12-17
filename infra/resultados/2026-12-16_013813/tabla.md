| Escenario | Msg TX | Bytes WAN | Latencia [ms] | Recuperados [%] |
|---|---|---|---|---|
| Cloud | 609 | 233447 | 121.9 | — |
| Edge | 91 | 39737 | 15.8 | — |
| Offline | 38 | 17847 | 30989.7 | 100.0 |
| Twin command | 30 | — | 45.2 | 100.0 |

### A. Crudo vs agregado (trafico WAN)

| Métrica | Valor |
|---|---|
| Duracion por modo [s] | 300 |
| Mensajes WAN crudo | 609 |
| Mensajes WAN agregado | 91 |
| Bytes WAN crudo (B_raw) | 233447 |
| Bytes WAN agregado (B_edge) | 39737 |
| R_trafico = 1 - B_edge/B_raw | 0.8 |

### B. Regla en Cloud vs en Edge (latencia de respuesta)

| Métrica | Valor |
|---|---|
| Edge (WAN 50 ms) mediana [ms] | 15.8 |
| Edge (WAN 50 ms) media [ms] | 15.0 |
| Edge (WAN 50 ms) p95 [ms] | 18.1 |
| Edge (WAN 50 ms) max [ms] | 60.1 |
| Cloud (WAN 50 ms) mediana [ms] | 121.9 |
| Cloud (WAN 50 ms) media [ms] | 120.6 |
| Cloud (WAN 50 ms) p95 [ms] | 128.5 |
| Cloud (WAN 50 ms) max [ms] | 130.3 |
| Edge (WAN 150 ms) mediana [ms] | 5.7 |
| Edge (WAN 150 ms) media [ms] | 5.7 |
| Edge (WAN 150 ms) p95 [ms] | 7.3 |
| Edge (WAN 150 ms) max [ms] | 7.3 |
| Cloud (WAN 150 ms) mediana [ms] | 317.4 |
| Cloud (WAN 150 ms) media [ms] | 316.8 |
| Cloud (WAN 150 ms) p95 [ms] | 319.1 |
| Cloud (WAN 150 ms) max [ms] | 319.9 |
| Repeticiones por configuracion | 20 |

### C. Desconexion del backend (store-and-forward)

| Métrica | Valor |
|---|---|
| Caida del backend [s] | 120 |
| Eventos generados durante la caida | 38 |
| Eventos generados en total | 50 |
| Backlog maximo | 36 |
| Tiempo de vaciado desde que vuelve la API [s] | 31.0 |
| Bytes reenviados en la recuperacion | 17847 |
| Eventos nuevos en BD | 50 |
| Recuperados [%] | 100.0 |
| event_id repetidos en eventos | 0 |
| event_id repetidos en lecturas | 0 |

### D. Convergencia del Digital Twin

| Métrica | Valor |
|---|---|
| Cambios de desired | 30 |
| Convergidos | 30 |
| T_conv media [ms] | 45.2 |
| T_conv desv. [ms] | 10.4 |
| T_conv p50 [ms] | 47.3 |
| T_conv p95 [ms] | 50.4 |
| T_conv max [ms] | 51.3 |
| Twin OFFLINE con el nodo caido | True |
| T_conv con nodo caido 5 s [ms] | 5266.1 |
| Convergencia tras reconectar [ms] | 266.3 |
| Sync final | SYNCED |
| Reinicios del nodo con twin SYNCED | 10 |
| Reinicios recuperados | 10 |
| Arranque -> desired reaplicado p50 [ms] | 67.8 |
| Arranque -> desired reaplicado max [ms] | 72.5 |

### E. Idempotencia (sin duplicados)

| Métrica | Valor |
|---|---|
| Duplicados emitidos por los nodos | 63 |
| Duplicados filtrados por el Edge | 63 |
| Re-POST: aceptados 1.er envio | 20 |
| Re-POST: aceptados 2.o envio | 0 |
| Re-POST: duplicados 2.o envio | 20 |
| eventos: total | 3471 |
| eventos: distintos | 3471 |
| lecturas: total (con event_id) | 3153 |
| lecturas: distintos | 3153 |
| count == count distinct | True |

### F. Caida del broker (buffer en el nodo, QoS 0)

| Métrica | Valor |
|---|---|
| Caida del broker [s] | 45 |
| Lecturas generadas por el nodo | 70 |
| Guardadas en la RAM del nodo | 44 |
| Lecturas distintas en BD | 70 |
| Recuperadas [%] | 100.0 |
| Duplicadas en BD | 0 |
| Reconexion del nodo [s] | 0.3 |
| Hueco maximo entre fechas [s] (periodo 1 s) | 3.8 |

### Conclusiones

- A: agregar en el Edge (una media por ventana de lecturas) redujo el trafico WAN de 233447 B a 39737 B: R_trafico = 83.0%.
- B: con WAN de 50 ms la regla en el Edge responde en 15.8 ms (mediana) frente a 121.9 ms en la nube (8x); la del Edge no depende de la WAN.
- B: con WAN de 150 ms la regla en el Edge responde en 5.7 ms (mediana) frente a 317.4 ms en la nube (56x); la del Edge no depende de la WAN.
- C: con el backend caido 120 s el buffer llego a 36 eventos y se vacio en 31.0 s tras volver la API (incluye la espera del backoff); recuperados 100.0 %, 0 duplicados en BD.
- D: T_conv medio 45.21 ms (p95 50.4 ms) en 30/30 cambios; con el nodo caido el twin quedo OFFLINE y convergio 266.3 ms despues de reconectar. Tras reiniciar el nodo, 10/10 veces recupero su desired (p50 67.84 ms).
- E: el Edge filtro 63 de 63 duplicados; el re-POST del mismo lote dio 0 aceptados y 20 duplicados; count == count distinct: True.
- F: con el broker caido 45 s el nodo guardo 44 lecturas en RAM; llegaron a la BD 70 de 70 (100.0 %), 0 duplicadas (hueco maximo entre fechas 3.77 s).
