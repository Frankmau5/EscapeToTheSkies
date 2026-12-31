using Microsoft.Xna.Framework;

namespace EscapeToTheSkies;

/// <summary>
/// Live heuristic speedrun AI bot that plans time-weighted platforming routes
/// using A*/Dijkstra over standable tiles and executes frame-by-frame controls.
/// </summary>
public sealed class SpeedrunBot
{
    private enum EdgeKind
    {
        Walk,
        Jump,
        Drop,
    }

    private readonly record struct Edge(int To, float CostSec, EdgeKind Kind);
    private readonly record struct Waypoint(int Tx, int Ty, EdgeKind Via);

    private readonly List<(int tx, int ty)> _nodes = new();
    private readonly int[,] _nodeGrid = new int[LevelData.Width, LevelData.Height];
    private List<Edge>[] _adj;
    private readonly HashSet<int> _goalNodes = new();

    private readonly List<Waypoint> _path = new();
    private int _pathIdx;
    private CoinSpawn? _targetCoin;
    private bool _goalReachable;

    private int _cachedSpeedLv = -1;
    private int _cachedHeightLv = -1;
    private int _cachedDurationLv = -1;
    private bool _graphInitialized;

    private bool _prevJumpHeld;
    private bool _wasOnGround;
    private float _sustainLeft;
    private float _stuckTimer;
    private float _recoveryTimer;
    private Vector2 _lastProgressPos;
    private int _lastPathIdx = -1;
    private float _replanCooldown;

    private StatType? _pendingShopBuy;
    private int _shopStep;

    public string StatusText { get; private set; } = "IDLE";

    public SpeedrunBot()
    {
        _adj = Array.Empty<List<Edge>>();
    }

    public void Reset()
    {
        _path.Clear();
        _pathIdx = 0;
        _targetCoin = null;
        _goalReachable = false;
        _prevJumpHeld = false;
        _wasOnGround = false;
        _sustainLeft = 0f;
        _stuckTimer = 0f;
        _recoveryTimer = 0f;
        _lastProgressPos = Vector2.Zero;
        _lastPathIdx = -1;
        _replanCooldown = 0f;
        _pendingShopBuy = null;
        _shopStep = 0;
        StatusText = "STARTING";
    }

    /// <summary>
    /// Computes the bot's input for a single fixed physics step.
    /// </summary>
    public BotInputFrame Update(float dt, Player player, PlayerStats stats, LevelData level)
    {
        EnsureGraph(stats, level);

        if (_replanCooldown > 0f)
        {
            _replanCooldown = MathF.Max(0f, _replanCooldown - dt);
        }

        // 1. Check if we can afford an upgrade right now (shop pauses timer -> 0.00s cost!)
        if (player.OnGround || _goalReachable)
        {
            StatType? upgrade = PickBestAffordableUpgrade(stats);
            if (upgrade.HasValue)
            {
                _pendingShopBuy = upgrade.Value;
                _shopStep = 0;
                _prevJumpHeld = false;
                StatusText = $"SHOP: {upgrade.Value}";
                return new BotInputFrame(0f, 0f, false, false, false, ShopTogglePressed: true);
            }
        }

        // 2. If target coin was just collected, clear path to replan immediately
        if (_targetCoin != null && _targetCoin.Collected)
        {
            _targetCoin = null;
            _path.Clear();
        }

        // 3. Replan on landing if we missed/fell, or if we have no path
        bool justLanded = player.OnGround && !_wasOnGround;
        _wasOnGround = player.OnGround;
        bool offCourse = justLanded && _pathIdx < _path.Count &&
            Math.Abs((int)MathF.Floor((player.Position.Y + 1f) / LevelData.TileSize) - _path[_pathIdx].Ty) > 2;

        if ((_path.Count == 0 || _pathIdx >= _path.Count || offCourse) && player.OnGround && _replanCooldown <= 0f)
        {
            PlanRoute(player, stats, level);
            _replanCooldown = 0.08f;
        }

        // 4. Stuck detection
        if (_pathIdx != _lastPathIdx)
        {
            _lastPathIdx = _pathIdx;
            _stuckTimer = 0f;
            _lastProgressPos = player.Position;
        }
        else if (Vector2.DistanceSquared(player.Position, _lastProgressPos) > 36f)
        {
            _stuckTimer = 0f;
            _lastProgressPos = player.Position;
        }
        else
        {
            _stuckTimer += dt;
            if (_stuckTimer > 0.75f)
            {
                _stuckTimer = 0f;
                _recoveryTimer = 0.22f;
                _path.Clear();
                if (player.OnGround)
                {
                    PlanRoute(player, stats, level);
                }
            }
        }

        // 5. Recovery micro-hop if stuck against a corner
        if (_recoveryTimer > 0f)
        {
            _recoveryTimer -= dt;
            bool press = player.OnGround;
            bool held = true;
            bool rel = !held && _prevJumpHeld;
            _prevJumpHeld = held;
            float dir = player.FacingRight ? -1f : 1f;
            StatusText = "RECOVER";
            return new BotInputFrame(dir, 0f, press, held, rel);
        }

        // 6. If grabbing an airborne coin directly above current standable tile
        if (_targetCoin != null && !_targetCoin.Collected && (_path.Count == 0 || _pathIdx >= _path.Count))
        {
            return SteerToPoint(player, _targetCoin.Position.X, _targetCoin.Position.Y, allowJump: true);
        }

        // 7. If no path (e.g. mid-air after spawn), steer toward center/goal
        if (_path.Count == 0 || _pathIdx >= _path.Count)
        {
            Vector2 goalCenter = new(level.GoalTriggerPx.Center.X, level.GoalTriggerPx.Bottom);
            return SteerToPoint(player, goalCenter.X, goalCenter.Y, allowJump: false);
        }

        // 8. Advance waypoints when reached
        while (_pathIdx < _path.Count)
        {
            Waypoint wp = _path[_pathIdx];
            float wx = wp.Tx * LevelData.TileSize + LevelData.TileSize * 0.5f;
            float wy = wp.Ty * LevelData.TileSize;

            bool nearX = MathF.Abs(player.Position.X - wx) <= 7f;
            bool nearY = MathF.Abs(player.Position.Y - wy) <= 5f;
            if (nearX && nearY && player.OnGround)
            {
                _pathIdx++;
            }
            else
            {
                break;
            }
        }

        if (_pathIdx >= _path.Count)
        {
            if (_targetCoin != null && !_targetCoin.Collected)
            {
                return SteerToPoint(player, _targetCoin.Position.X, _targetCoin.Position.Y, allowJump: true);
            }
            Vector2 goalCenter = new(level.GoalTriggerPx.Center.X, level.GoalTriggerPx.Bottom);
            return SteerToPoint(player, goalCenter.X, goalCenter.Y, allowJump: false);
        }

        Waypoint cur = _path[_pathIdx];
        float targetX = cur.Tx * LevelData.TileSize + LevelData.TileSize * 0.5f;
        float targetY = cur.Ty * LevelData.TileSize;

        // If at the final waypoint and it's the goal, walk into the arch center
        if (_goalReachable && _pathIdx == _path.Count - 1)
        {
            targetX = level.GoalTriggerPx.Center.X;
        }

        return ExecuteWaypoint(player, stats, level, cur, targetX, targetY);
    }

    /// <summary>
    /// Drives the ShopOverlay to buy the queued upgrade and close the shop.
    /// </summary>
    public BotInputFrame UpdateShop(PlayerStats stats)
    {
        if (!_pendingShopBuy.HasValue)
        {
            _pendingShopBuy = PickBestAffordableUpgrade(stats);
            if (!_pendingShopBuy.HasValue)
            {
                return new BotInputFrame(0f, 0f, false, false, false, ShopTogglePressed: true);
            }
        }

        // ShopOverlay order: 0 = Speed, 1 = JumpHeight, 2 = JumpDuration (resets to 0 on open)
        int targetIndex = _pendingShopBuy.Value switch
        {
            StatType.Speed => 0,
            StatType.JumpHeight => 1,
            StatType.JumpDuration => 2,
            _ => 0,
        };

        if (_shopStep < targetIndex)
        {
            _shopStep++;
            return new BotInputFrame(0f, 0f, false, false, false, MenuMoveY: 1);
        }

        if (stats.CanAfford(_pendingShopBuy.Value))
        {
            return new BotInputFrame(0f, 0f, false, false, false, ConfirmPressed: true);
        }

        _pendingShopBuy = null;
        return new BotInputFrame(0f, 0f, false, false, false, ShopTogglePressed: true);
    }

    private BotInputFrame ExecuteWaypoint(
        Player player,
        PlayerStats stats,
        LevelData level,
        Waypoint wp,
        float targetX,
        float targetY)
    {
        float dx = targetX - player.Position.X;
        float dy = targetY - player.Position.Y; // negative = target is higher

        float moveX = MathF.Abs(dx) > 3f ? MathF.Sign(dx) : Math.Clamp(dx / 3f, -1f, 1f);
        float moveY = 0f;
        bool jumpPressed = false;
        bool jumpHeld = false;

        if (wp.Via == EdgeKind.Drop)
        {
            if (player.OnGround && MathF.Abs(dx) < 12f && IsOnOneWay(player, level))
            {
                moveY = 1f;
                jumpPressed = true;
            }
        }
        else if (wp.Via == EdgeKind.Jump)
        {
            if (player.OnGround)
            {
                // Jump if target is higher and close (without a low ceiling above), or when leading foot reaches platform edge
                int pTx = (int)MathF.Floor(player.Position.X / LevelData.TileSize);
                int pTy = (int)MathF.Floor((player.Position.Y + 1f) / LevelData.TileSize);
                bool onOverhangUnder = LevelData.IsSolid(level.GetTile(pTx, wp.Ty))
                                    || LevelData.IsSolid(level.GetTile(pTx, wp.Ty + 1));
                float leadX = onOverhangUnder
                    ? player.Position.X
                    : player.Position.X + Math.Sign(dx) * (Player.HalfW - 1f);
                int leadTx = (int)MathF.Floor(leadX / LevelData.TileSize);
                bool atPlatformEdge = !LevelData.IsStandable(level.GetTile(leadTx, pTy));
                bool lowCeiling = LevelData.IsSolid(level.GetTile(pTx, pTy - 2))
                               || LevelData.IsSolid(level.GetTile(pTx, pTy - 3))
                               || LevelData.IsSolid(level.GetTile(pTx, pTy - 4));

                if (atPlatformEdge || (!lowCeiling && !onOverhangUnder && dy < -4f && MathF.Abs(dx) <= 32f))
                {
                    jumpPressed = true;
                    jumpHeld = true;
                    _sustainLeft = stats.JumpSustainTime;
                }
            }
            else
            {
                // Hold jump sustain until we're comfortably above the target ledge and over it
                bool alreadyAboveAndClose = player.Position.Y < targetY - 10f && MathF.Abs(dx) < 14f;
                jumpHeld = player.Velocity.Y < 0f && !alreadyAboveAndClose;
                if (jumpHeld && _sustainLeft > 0f)
                {
                    _sustainLeft = MathF.Max(0f, _sustainLeft - (1f / 60f));
                }
                else if (!jumpHeld)
                {
                    _sustainLeft = 0f;
                }
            }
        }

        // Use deterministic physics rollout in air during jumps to avoid head-bonks and overshoots
        if (!player.OnGround && wp.Via == EdgeKind.Jump)
        {
            moveX = PickBestAirMoveX(player, stats, level, wp.Tx, wp.Ty, targetX, targetY);
        }
        // Prevent overshooting narrow landing platforms when falling onto them
        else if (!player.OnGround && dy >= -4f && MathF.Abs(dx) < 6f)
        {
            moveX = Math.Clamp(dx / 6f, -0.45f, 0.45f);
        }

        bool jumpReleased = !jumpHeld && _prevJumpHeld;
        _prevJumpHeld = jumpHeld;
        StatusText = $"{wp.Via}->{wp.Tx},{wp.Ty}";
        return new BotInputFrame(moveX, moveY, jumpPressed, jumpHeld, jumpReleased);
    }

    private float PickBestAirMoveX(
        Player player,
        PlayerStats stats,
        LevelData level,
        int targetTx,
        int targetTy,
        float targetX,
        float targetY)
    {
        const float dt = 1f / 60f;
        float defaultMove = MathF.Abs(targetX - player.Position.X) > 3f
            ? MathF.Sign(targetX - player.Position.X)
            : Math.Clamp((targetX - player.Position.X) / 3f, -1f, 1f);

        float[] candidates = { defaultMove, 1f, -1f, 0.5f, -0.5f, 0.25f, -0.25f, 0f };
        float bestCand = defaultMove;
        float bestScore = float.NegativeInfinity;

        foreach (float cand in candidates)
        {
            float x = player.Position.X;
            float y = player.Position.Y;
            float vx = player.Velocity.X;
            float vy = player.Velocity.Y;
            float sustain = _sustainLeft;
            bool bonked = false;
            bool landedOnTarget = false;
            float minY = y;
            float bestDistAtHeight = float.PositiveInfinity;

            for (int step = 0; step < 54; step++)
            {
                float mx = y > targetY + 12f ? cand : Math.Clamp((targetX - x) / 6f, -1f, 1f);
                float targetVx = mx * stats.RunSpeed;
                if (vx < targetVx) vx = MathF.Min(targetVx, vx + stats.AirAccel * dt);
                else if (vx > targetVx) vx = MathF.Max(targetVx, vx - stats.AirAccel * dt);

                bool aboveClose = y < targetY - 10f && MathF.Abs(targetX - x) < 14f;
                float gScale = 1f;
                if (vy < 0f && !aboveClose && sustain > 0f)
                {
                    gScale = PlayerStats.SustainGravityScale;
                    sustain -= dt;
                }
                else if (MathF.Abs(vy) < PlayerStats.ApexThresholdVy)
                {
                    gScale = PlayerStats.ApexGravityScale;
                }
                else if (vy > 0f)
                {
                    gScale = PlayerStats.FallGravityScale;
                }

                vy = MathF.Min(PlayerStats.MaxFallSpeed, vy + PlayerStats.BaseGravity * gScale * dt);

                // Move X + solid collision
                float nextX = Math.Clamp(x + vx * dt, Player.HalfW, LevelData.WorldWidthPx - Player.HalfW);
                int topT = (int)MathF.Floor((y - Player.HeightPx + 1f) / LevelData.TileSize);
                int botT = (int)MathF.Floor((y - 1f) / LevelData.TileSize);
                int leftT = (int)MathF.Floor((nextX - Player.HalfW) / LevelData.TileSize);
                int rightT = (int)MathF.Floor((nextX + Player.HalfW - 0.01f) / LevelData.TileSize);
                for (int ty = topT; ty <= botT; ty++)
                {
                    for (int tx = leftT; tx <= rightT; tx++)
                    {
                        if (!LevelData.IsSolid(level.GetTile(tx, ty))) continue;
                        if (vx > 0f) { nextX = tx * LevelData.TileSize - Player.HalfW; vx = 0f; }
                        else if (vx < 0f) { nextX = (tx + 1) * LevelData.TileSize + Player.HalfW; vx = 0f; }
                    }
                }
                x = nextX;

                // Move Y + solid/one-way collision
                float prevY = y;
                y += vy * dt;
                int lT = (int)MathF.Floor((x - Player.HalfW + 0.5f) / LevelData.TileSize);
                int rT = (int)MathF.Floor((x + Player.HalfW - 0.5f) / LevelData.TileSize);
                if (vy < 0f)
                {
                    int headT = (int)MathF.Floor((y - Player.HeightPx) / LevelData.TileSize);
                    for (int tx = lT; tx <= rT; tx++)
                    {
                        if (LevelData.IsSolid(level.GetTile(tx, headT)))
                        {
                            bonked = true;
                            break;
                        }
                    }
                    if (bonked) break;
                }
                else
                {
                    int feetT = (int)MathF.Floor((y - 0.01f) / LevelData.TileSize);
                    int startT = (int)MathF.Floor((prevY - 0.01f) / LevelData.TileSize);
                    bool hitFloor = false;
                    for (int ty = Math.Max(0, startT); ty <= feetT && !hitFloor; ty++)
                    {
                        float tileTop = ty * LevelData.TileSize;
                        for (int tx = lT; tx <= rT; tx++)
                        {
                            TileType t = level.GetTile(tx, ty);
                            if (LevelData.IsSolid(t) || (LevelData.IsOneWay(t) && prevY <= tileTop + 2.5f))
                            {
                                y = tileTop;
                                hitFloor = true;
                                if (ty == targetTy && MathF.Abs(x - targetX) <= 24f)
                                {
                                    landedOnTarget = true;
                                }
                                break;
                            }
                        }
                    }
                    if (hitFloor) break;
                }

                if (y < minY) minY = y;
                if (y <= targetY + 2f)
                {
                    bestDistAtHeight = MathF.Min(bestDistAtHeight, MathF.Abs(x - targetX));
                }
            }

            float score;
            if (bonked)
            {
                score = -5000f - MathF.Abs(x - targetX);
            }
            else if (landedOnTarget)
            {
                score = 10000f - MathF.Abs(x - targetX);
            }
            else if (!float.IsPositiveInfinity(bestDistAtHeight))
            {
                score = 1000f - bestDistAtHeight;
            }
            else
            {
                score = -MathF.Abs(x - targetX) - MathF.Max(0f, minY - targetY) * 2f;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestCand = cand;
            }
        }

        return bestCand;
    }

    private BotInputFrame SteerToPoint(Player player, float targetX, float targetY, bool allowJump)
    {
        float dx = targetX - player.Position.X;
        float dy = targetY - player.Position.Y;
        float moveX = MathF.Abs(dx) > 3f ? MathF.Sign(dx) : Math.Clamp(dx / 3f, -1f, 1f);

        bool jumpPressed = allowJump && player.OnGround && dy < -8f;
        bool jumpHeld = allowJump && (jumpPressed || (!player.OnGround && player.Velocity.Y < 0f && player.Position.Y > targetY));
        bool jumpReleased = !jumpHeld && _prevJumpHeld;
        _prevJumpHeld = jumpHeld;

        return new BotInputFrame(moveX, 0f, jumpPressed, jumpHeld, jumpReleased);
    }

    private StatType? PickBestAffordableUpgrade(PlayerStats stats)
    {
        // If goal is already reachable, prioritize Speed first for fastest climb
        if (_goalReachable)
        {
            if (stats.CanAfford(StatType.Speed)) return StatType.Speed;
            if (stats.CanAfford(StatType.JumpHeight)) return StatType.JumpHeight;
            if (stats.CanAfford(StatType.JumpDuration)) return StatType.JumpDuration;
            return null;
        }

        // Otherwise prioritize vertical unlock (JumpHeight -> JumpDuration -> Speed)
        StatType[] order = { StatType.JumpHeight, StatType.JumpDuration, StatType.Speed };
        StatType? best = null;
        int bestLv = int.MaxValue;
        foreach (StatType st in order)
        {
            if (stats.CanAfford(st) && stats.GetLevel(st) < bestLv)
            {
                bestLv = stats.GetLevel(st);
                best = st;
            }
        }
        return best;
    }

    private void PlanRoute(Player player, PlayerStats stats, LevelData level)
    {
        _path.Clear();
        _pathIdx = 0;

        int startNode = FindNearestStandableNode(player.Position);
        if (startNode < 0)
        {
            StatusText = "NO_NODE";
            return;
        }

        // Run Dijkstra from startNode
        int n = _nodes.Count;
        var dist = new float[n];
        var prev = new int[n];
        var prevKind = new EdgeKind[n];
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(prev, -1);

        var pq = new PriorityQueue<int, float>();
        dist[startNode] = 0f;
        pq.Enqueue(startNode, 0f);

        while (pq.Count > 0)
        {
            pq.TryDequeue(out int u, out float d);
            if (d > dist[u]) continue;

            foreach (Edge e in _adj[u])
            {
                float nd = d + e.CostSec;
                if (nd < dist[e.To])
                {
                    dist[e.To] = nd;
                    prev[e.To] = u;
                    prevKind[e.To] = e.Kind;
                    pq.Enqueue(e.To, nd);
                }
            }
        }

        // 1. Check if any goal node is reachable
        int bestGoal = -1;
        float bestGoalDist = float.PositiveInfinity;
        foreach (int g in _goalNodes)
        {
            if (dist[g] < bestGoalDist)
            {
                bestGoalDist = dist[g];
                bestGoal = g;
            }
        }

        if (bestGoal >= 0)
        {
            _goalReachable = true;
            _targetCoin = null;
            ReconstructPath(startNode, bestGoal, prev, prevKind);
            StatusText = $"GOAL ({bestGoalDist:0.0}s)";
            return;
        }

        _goalReachable = false;

        // 2. Otherwise find the best reachable uncollected coin
        JumpEnvelope env = PlayerStats.SimulateMaxJump(stats.SpeedLevel, stats.JumpHeightLevel, stats.JumpDurationLevel);
        CoinSpawn? bestCoin = null;
        int bestCoinNode = -1;
        float bestScore = float.NegativeInfinity;

        foreach (CoinSpawn coin in level.Coins)
        {
            if (coin.Collected) continue;

            int cx = (int)MathF.Floor(coin.Position.X / LevelData.TileSize);
            int cy = (int)MathF.Floor(coin.Position.Y / LevelData.TileSize);

            int localBestNode = -1;
            float localBestTime = float.PositiveInfinity;

            // Prefer standable tiles directly under/beside the coin so we don't try to jump across gaps via SteerToPoint
            for (int ty = cy; ty <= Math.Min(LevelData.Height - 1, cy + 4); ty++)
            {
                for (int tx = Math.Max(0, cx - 2); tx <= Math.Min(LevelData.Width - 1, cx + 2); tx++)
                {
                    int node = _nodeGrid[tx, ty];
                    if (node < 0 || float.IsPositiveInfinity(dist[node])) continue;

                    float dx = MathF.Abs(tx - cx) * LevelData.TileSize;
                    float dy = (ty - cy) * LevelData.TileSize;
                    bool isDirectStand = Math.Abs(tx - cx) <= 1 && ty == cy + 1;
                    if (!isDirectStand && !(dy >= 0 && dy <= env.MaxHeightPx - 4f && dx <= 24f && HasJumpClearance(level, tx, ty, cx, cy)))
                    {
                        continue;
                    }

                    float approachTime = dist[node] + (isDirectStand ? 0f : 0.35f);
                    if (approachTime < localBestTime)
                    {
                        localBestTime = approachTime;
                        localBestNode = node;
                    }
                }
            }

            if (localBestNode >= 0)
            {
                float score = coin.Value / (localBestTime + 0.35f);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCoin = coin;
                    bestCoinNode = localBestNode;
                }
            }
        }

        if (bestCoin != null && bestCoinNode >= 0)
        {
            _targetCoin = bestCoin;
            ReconstructPath(startNode, bestCoinNode, prev, prevKind);
            StatusText = $"COIN +{bestCoin.Value}";
        }
        else
        {
            // Fallback: climb to highest reachable node
            int highestNode = startNode;
            for (int i = 0; i < n; i++)
            {
                if (!float.IsPositiveInfinity(dist[i]) && _nodes[i].ty < _nodes[highestNode].ty)
                {
                    highestNode = i;
                }
            }
            ReconstructPath(startNode, highestNode, prev, prevKind);
            StatusText = "CLIMB";
        }
    }

    private void ReconstructPath(int startNode, int targetNode, int[] prev, EdgeKind[] prevKind)
    {
        var rev = new List<Waypoint>();
        int cur = targetNode;
        while (cur != -1 && cur != startNode)
        {
            var (tx, ty) = _nodes[cur];
            rev.Add(new Waypoint(tx, ty, prevKind[cur]));
            cur = prev[cur];
        }
        rev.Reverse();
        _path.AddRange(rev);
    }

    private int FindNearestStandableNode(Vector2 feetPos)
    {
        int tx = Math.Clamp((int)MathF.Floor(feetPos.X / LevelData.TileSize), 0, LevelData.Width - 1);
        int ty = Math.Clamp((int)MathF.Floor((feetPos.Y + 1f) / LevelData.TileSize), 0, LevelData.Height - 1);

        int exact = _nodeGrid[tx, ty];
        if (exact >= 0) return exact;

        int best = -1;
        float bestDistSq = float.PositiveInfinity;
        for (int i = 0; i < _nodes.Count; i++)
        {
            float nx = _nodes[i].tx * LevelData.TileSize + LevelData.TileSize * 0.5f;
            float ny = _nodes[i].ty * LevelData.TileSize;
            float d2 = (nx - feetPos.X) * (nx - feetPos.X) + (ny - feetPos.Y) * (ny - feetPos.Y);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = i;
            }
        }
        return best;
    }

    private void EnsureGraph(PlayerStats stats, LevelData level)
    {
        if (!_graphInitialized)
        {
            BuildNodes(level);
            _graphInitialized = true;
        }

        if (_cachedSpeedLv == stats.SpeedLevel &&
            _cachedHeightLv == stats.JumpHeightLevel &&
            _cachedDurationLv == stats.JumpDurationLevel)
        {
            return;
        }

        _cachedSpeedLv = stats.SpeedLevel;
        _cachedHeightLv = stats.JumpHeightLevel;
        _cachedDurationLv = stats.JumpDurationLevel;
        RebuildEdges(stats, level);
    }

    private void BuildNodes(LevelData level)
    {
        _nodes.Clear();
        _goalNodes.Clear();

        for (int x = 0; x < LevelData.Width; x++)
        {
            for (int y = 0; y < LevelData.Height; y++)
            {
                _nodeGrid[x, y] = -1;
            }
        }

        int goalMinTx = (level.GoalTriggerPx.Left / LevelData.TileSize) - 1;
        int goalMaxTx = (level.GoalTriggerPx.Right / LevelData.TileSize) + 1;
        int goalFloorTy = level.GoalTriggerPx.Bottom / LevelData.TileSize;

        for (int ty = 1; ty < LevelData.Height; ty++)
        {
            for (int tx = 0; tx < LevelData.Width; tx++)
            {
                if (LevelData.IsStandable(level.GetTile(tx, ty)) &&
                    !LevelData.IsSolid(level.GetTile(tx, ty - 1)))
                {
                    int idx = _nodes.Count;
                    _nodes.Add((tx, ty));
                    _nodeGrid[tx, ty] = idx;

                    if (ty == goalFloorTy && tx >= goalMinTx && tx <= goalMaxTx)
                    {
                        _goalNodes.Add(idx);
                    }
                }
            }
        }
    }

    private void RebuildEdges(PlayerStats stats, LevelData level)
    {
        int n = _nodes.Count;
        var adj = new List<Edge>[n];
        for (int i = 0; i < n; i++) adj[i] = new List<Edge>(16);

        JumpEnvelope env = PlayerStats.SimulateMaxJump(stats.SpeedLevel, stats.JumpHeightLevel, stats.JumpDurationLevel);
        float maxUpPx = env.MaxHeightPx - 4f;
        float maxHorizPx = env.MaxDistancePx * 0.80f;
        float runSpeed = stats.RunSpeed;

        for (int i = 0; i < n; i++)
        {
            var (tx, ty) = _nodes[i];

            // Walk left / right
            foreach (int dx in new[] { -1, 1 })
            {
                int nx = tx + dx;
                if (nx >= 0 && nx < LevelData.Width && _nodeGrid[nx, ty] >= 0)
                {
                    adj[i].Add(new Edge(_nodeGrid[nx, ty], LevelData.TileSize / runSpeed, EdgeKind.Walk));
                }
            }

            // Jumps & Drops to nearby standable nodes
            for (int j = 0; j < n; j++)
            {
                if (i == j) continue;
                var (nx, ny) = _nodes[j];

                float dyPx = (ty - ny) * LevelData.TileSize; // positive = higher
                float dxPx = MathF.Abs(nx - tx) * LevelData.TileSize;

                if (dyPx > maxUpPx) continue;
                if (dxPx > maxHorizPx * 2.2f) continue;

                if (dyPx >= 0f)
                {
                    float heightRatio = Math.Clamp(dyPx / MathF.Max(1f, maxUpPx), 0f, 1f);
                    // Require slight vertical margin when jumping up onto a solid block so we clear its underside cleanly
                    if (dyPx > 0f && LevelData.IsSolid(level.GetTile(nx, ny)) && dyPx > maxUpPx * 0.90f)
                    {
                        continue;
                    }
                    float allowedDx = maxHorizPx * (1.0f - 0.35f * heightRatio) + 10f;
                    if (dxPx <= allowedDx && HasJumpClearance(level, tx, ty, nx, ny))
                    {
                        float horizTime = dxPx / runSpeed;
                        float vertTime = env.AirTimeSec * (0.45f + 0.55f * heightRatio);
                        float limitPenalty = (heightRatio > 0.85f && dxPx > maxHorizPx * 0.50f) ? 0.50f : 0f;
                        float cost = MathF.Max(horizTime, vertTime) + 0.06f + limitPenalty;
                        adj[i].Add(new Edge(j, cost, EdgeKind.Jump));
                    }
                }
                else
                {
                    float dropPx = -dyPx;
                    float dropFactor = 1f + MathF.Min(2f, dropPx / 64f) * 0.45f;
                    if (dxPx <= maxHorizPx * dropFactor && HasDropClearance(level, tx, ty, nx, ny))
                    {
                        float dropTime = MathF.Sqrt(2f * dropPx / PlayerStats.BaseGravity);
                        float cost = MathF.Max(dxPx / runSpeed, dropTime) + 0.04f;
                        adj[i].Add(new Edge(j, cost, EdgeKind.Drop));
                    }
                }
            }
        }

        // Copy into _adj
        Array.Resize(ref _adj, n);
        for (int i = 0; i < n; i++) _adj[i] = adj[i];
    }

    private static bool HasJumpClearance(LevelData level, int tx0, int ty0, int tx1, int ty1)
    {
        // Check takeoff headroom
        if (LevelData.IsSolid(level.GetTile(tx0, ty0 - 2))) return false;

        // Cannot jump straight up through a solid tile
        if (tx0 == tx1 && ty1 < ty0 && LevelData.IsSolid(level.GetTile(tx1, ty1))) return false;

        // When jumping up onto an exposed solid overhang edge, verify the open approach column beside tx1
        if (ty1 < ty0 && tx1 != tx0 && LevelData.IsSolid(level.GetTile(tx1, ty1)))
        {
            int? clearX = !LevelData.IsSolid(level.GetTile(tx1 - 1, ty1))
                ? tx1 - 1
                : (!LevelData.IsSolid(level.GetTile(tx1 + 1, ty1)) ? tx1 + 1 : null);
            if (!clearX.HasValue) return false;
            // Don't try to jump around a low solid overhang from directly underneath it
            if (ty0 - ty1 <= 5 && LevelData.IsSolid(level.GetTile(tx0, ty1))) return false;

            // Check that the approach column beside the edge is clear and takeoff isn't blocked
            for (int y = ty0 - 1; y >= ty1 - 1; y--)
            {
                if (LevelData.IsSolid(level.GetTile(clearX.Value, y))) return false;
            }
            return true;
        }

        // Sample points along the bounding corridor for solid walls/ceilings blocking vertical passage
        int steps = Math.Max(3, Math.Max(Math.Abs(tx1 - tx0), Math.Abs(ty1 - ty0)) * 2);
        for (int s = 1; s < steps; s++)
        {
            float t = s / (float)steps;
            int sx = (int)MathF.Round(MathHelper.Lerp(tx0, tx1, t));
            float arcLift = 1.2f * MathF.Sin(t * MathF.PI);
            int sy = (int)MathF.Round(MathHelper.Lerp(ty0 - 1, ty1 - 1, t) - arcLift);
            if (sx == tx1 && (sy == ty1 || sy == ty1 + 1)) continue;
            if (LevelData.IsSolid(level.GetTile(sx, sy)))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasDropClearance(LevelData level, int tx0, int ty0, int tx1, int ty1)
    {
        if (tx0 == tx1)
        {
            if (!LevelData.IsOneWay(level.GetTile(tx0, ty0))) return false;
        }
        else
        {
            // Only drop directly off an exposed platform edge toward tx1 (no walking over solid tiles to get under them)
            int dir = Math.Sign(tx1 - tx0);
            if (LevelData.IsStandable(level.GetTile(tx0 + dir, ty0))) return false;
        }

        int minX = Math.Min(tx0, tx1);
        int maxX = Math.Max(tx0, tx1);
        for (int y = ty0 + 1; y < ty1; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (LevelData.IsSolid(level.GetTile(x, y)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsOnOneWay(Player player, LevelData level)
    {
        int feetTile = (int)MathF.Floor((player.Position.Y + 1f) / LevelData.TileSize);
        int tx = (int)MathF.Floor(player.Position.X / LevelData.TileSize);
        return LevelData.IsOneWay(level.GetTile(tx, feetTile));
    }
}
