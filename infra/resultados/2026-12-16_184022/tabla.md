| Escenario | Msg TX | Bytes WAN | Latencia [ms] | Recuperados [%] |
|---|---|---|---|---|
| Cloud | — | — | — | — |
| Edge | — | — | — | — |
| Offline | — | — | — | — |
| Twin command | 10 | — | 45.2 | 100.0 |

### D. Convergencia del Digital Twin

| Métrica | Valor |
|---|---|
| Cambios de desired | 10 |
| Convergidos | 10 |
| T_conv media [ms] | 45.2 |
| T_conv desv. [ms] | 13.3 |
| T_conv p50 [ms] | 49.5 |
| T_conv p95 [ms] | 51.5 |
| T_conv max [ms] | 51.5 |
| Twin OFFLINE con el nodo caido | True |
| T_conv con nodo caido 5 s [ms] | 5274.4 |
| Convergencia tras reconectar [ms] | 308.2 |
| Sync final | SYNCED |
| Reinicios del nodo con twin SYNCED | 3 |
| Reinicios recuperados | 3 |
| Arranque -> desired reaplicado p50 [ms] | 74.3 |
| Arranque -> desired reaplicado max [ms] | 77.4 |

### Conclusiones

- D: T_conv medio 45.17 ms (p95 51.5 ms) en 10/10 cambios; con el nodo caido el twin quedo OFFLINE y convergio 308.2 ms despues de reconectar. Tras reiniciar el nodo, 3/3 veces recupero su desired (p50 74.26 ms).
