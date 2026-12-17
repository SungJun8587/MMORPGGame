RQ06A - Corner alpha coverage
Apply after RQ05B. Rebuild and restart client.
Independent smoothstep coverage for horizontal and vertical outer edges is multiplied.
Single-edge coverage is unchanged; corners fade more strongly without the min() diagonal derivative discontinuity.
World-space feather width, interior early-out, PArgb channel scaling, opacity detection, and decode lifetime remain unchanged.
No image, collision, settings, or GPU shader changes.
Both full and preview use the same function; pixel sampling can differ by resolution.
Validation: mathematical coverage bounds and single-edge equivalence checked; ZIP and BOM checked.
Windows compilation, visual output and performance not tested.
