| arm | model | episodes | success | mean turns | mean tool calls | mean cost |
|---|---|---|---|---|---|---|
| Dp | gemini | 12 | 12/12 | 7.33 | 6.33 | $0.0502 |
| Dp | sonnet | 12 | 12/12 | 6.50 | 6.08 | $0.0179 |
| Dp | terra | 12 | 12/12 | 8.42 | 8.08 | $0.0251 |
| Dp | all | 36 | 36/36 | 7.42 | 6.83 | $0.0311 |
| Dd | gemini | 12 | 12/12 | 4.75 | 3.75 | $0.0213 |
| Dd | sonnet | 12 | 12/12 | 4.75 | 4.25 | $0.0152 |
| Dd | terra | 12 | 12/12 | 4.67 | 4.00 | $0.0136 |
| Dd | all | 36 | 36/36 | 4.72 | 4.00 | $0.0167 |

| Dd − Dp, paired | pairs | mean difference | 95% CI (bootstrap over tasks) | Dd lower / tie / higher |
|---|---|---|---|---|
| success | 36 | +0.0 pts | [+0.0 pts, +0.0 pts] | 0 / 36 / 0 |
| turns | 36 | -2.69 | [-3.25, -2.08] | 32 / 2 / 2 |
| tool calls | 36 | -2.83 | [-3.31, -2.31] | 32 / 1 / 3 |
| cost | 36 | $-0.0144 | [$-0.0179, $-0.0106] | 31 / 0 / 5 |
