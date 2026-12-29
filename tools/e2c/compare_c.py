from pathlib import Path
import sys,time
sys.path.insert(0,'.tools/mlbench')
s=Path('tools/e2/compare.py').read_text().replace('results/e2/pilot','results/e2c')
s=s[:s.index('for tag in ([')]+"for tag in ['C42','C17','C73']:\n"+s[s.index('    enc=Candidate'):]
while not Path('results/e2c/C73-export.json').exists():time.sleep(2)
exec(compile(s,'compare_c','exec'))
