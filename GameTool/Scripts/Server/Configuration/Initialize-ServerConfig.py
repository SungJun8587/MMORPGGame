import argparse
from server_config_bundle import initialize
p=argparse.ArgumentParser(); p.add_argument('--output',required=True); p.add_argument('--secrets',required=True); p.add_argument('--release',required=True)
a=p.parse_args()
try: initialize(a.output,a.secrets,a.release)
except (ValueError,OSError,KeyError,TypeError): p.exit(1,'Configuration generation failed; check inputs, permissions and output path.\n')
print('PASS configuration bundle generated')
