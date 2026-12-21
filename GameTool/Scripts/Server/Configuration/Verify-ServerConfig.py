import argparse
from server_config_bundle import verify
p=argparse.ArgumentParser(); p.add_argument('--root',required=True); a=p.parse_args()
try: verify(a.root)
except (ValueError,OSError,KeyError,TypeError): p.exit(1,'Configuration verification failed.\n')
print('PASS single-Gateway baseline configuration')
