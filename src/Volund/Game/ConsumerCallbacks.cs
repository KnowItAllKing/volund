using System;
using UnityEngine;
using Volund.Control;

namespace Volund.Game
{
    [CallbackWrapper]
    internal sealed class StepCallback
    {
        private readonly MotionStep _step;
        private readonly Contracts.Step _portable;
        private readonly ContractAdapter _adapter;

        internal bool IsPortable => _portable != null;

        internal StepCallback(Contracts.Step step)
        {
            _portable = step;
            _adapter = new ContractAdapter();
        }

        internal StepCallback(MotionStep step) => _step = step ?? throw new ArgumentNullException(nameof(step));

        internal bool Call<TState>(CallbackGuard guard, in MotionFrame frame, Func<TState, bool> decide, TState state,
            out MotionCommand command, out string error)
        {
            command = default;
            error = null;
            guard.Enter();
            try
            {
                if (_portable == null)
                    command = _step(in frame);
                else
                {
                    var measurements = _adapter.Measure(in frame);
                    command = ContractAdapter.Convert(_portable(in measurements));
                }
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    [CallbackWrapper]
    internal sealed class WindCallback
    {
        private readonly WindSample _sample;

        internal WindCallback(WindSample sample) => _sample = sample ?? throw new ArgumentNullException(nameof(sample));

        internal bool Call<TState>(CallbackGuard guard, Player player, Vector3 position, Func<TState, bool> decide, TState state,
            out Vector3 push, out string error)
        {
            push = Vector3.zero;
            error = null;
            guard.Enter();
            try
            {
                push = _sample(player, position);
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }
}
